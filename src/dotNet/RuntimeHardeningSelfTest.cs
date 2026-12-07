using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

namespace DesktopAICompanion
{
    /// <summary>
    /// In-process port of the former tests\pettyperegistry-selftest.ps1. The PowerShell harness
    /// LoadFrom-ed the shipped assembly under Windows PowerShell 5.1 (.NET Framework); on .NET 10 no
    /// PowerShell hosts a net10 assembly, so the registry-lifecycle assertions run here as the
    /// --pettyperegistry-selftest flag, using the app's own internal types directly.
    /// </summary>
    internal static class CompanionTypeRegistrySelfTest
    {
        public static bool Run()
        {
            var sb = new StringBuilder();
            bool ok = true;
            void Check(string name, bool cond) { sb.AppendLine((cond ? "PASS: " : "FAIL: ") + name); if (!cond) ok = false; }
            // Parallel mutation workers share HKCU even when TEMP and data roots differ. Own a
            // sibling root, including its parents, so no run deletes another run's open fixture.
            string registryNamespace = Guid.NewGuid().ToString("N");
            string registryParent = @"Software\DesktopAICompanion-SelfTest-" + registryNamespace;
            sb.AppendLine("NOTE: registry scratch namespace " + registryNamespace);

            FieldInfo dispX = typeof(Xml).GetField("disposed", BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo dispA = typeof(Animations).GetField("disposed", BindingFlags.NonPublic | BindingFlags.Instance);
            bool Disposed(FieldInfo f, object o) { return (bool)f.GetValue(o); }

            try
            {
                var reg = new CompanionTypeRegistry();
                CompanionTypeRegistry.Entry tmp;

                var x1 = new Xml(1); var a1 = new Animations(x1);
                CompanionTypeRegistry.Entry e1 = reg.Add("pink_sheep", x1, a1);
                Check("Add starts at refcount 0", e1.RefCount == 0);
                Check("entry is registered", reg.TryGet("pink_sheep", out tmp));
                reg.Increment(e1); reg.Increment(e1);
                Check("two Increments -> refcount 2", e1.RefCount == 2);
                reg.Decrement(e1);
                Check("one Decrement -> still alive at 1", e1.RefCount == 1 && reg.TryGet("pink_sheep", out tmp));
                Check("pair NOT disposed while refcount > 0", !Disposed(dispX, x1));
                reg.Decrement(e1);
                Check("removed from registry at refcount 0", !reg.TryGet("pink_sheep", out tmp));
                Check("Xml+Animations disposed exactly at zero", Disposed(dispX, x1) && Disposed(dispA, a1));

                bool threw = false;
                try { reg.Decrement(e1); } catch { threw = true; }
                Check("double-Decrement past zero is safe", !threw);

                // A same-Xml re-add keeps the entry and its reference count (RA-226): until 2026-10-01 it
                // replaced the entry with a fresh one at 0, so a live pet's Decrement would have disposed the
                // shared pair under the new entry. WITNESS after it: a different Xml under the same id still
                // displaces an unused entry and disposes its pair.
                var xRe = new Xml(1); var aRe = new Animations(xRe);
                CompanionTypeRegistry.Entry eRe = reg.Add("re_add", xRe, aRe);
                reg.Increment(eRe);
                CompanionTypeRegistry.Entry eReAgain = reg.Add("re_add", xRe, aRe);
                Check("re-add: the same pair re-added keeps its entry and its reference count",
                    ReferenceEquals(eReAgain, eRe) && eRe.RefCount == 1 && reg.TryGet("re_add", out tmp) && ReferenceEquals(tmp, eRe));
                Check("re-add: ...and the live pair is not disposed by the re-add", !Disposed(dispX, xRe) && !Disposed(dispA, aRe));
                reg.Decrement(eRe);
                Check("re-add: the one Decrement after the re-add still disposes the pair at zero",
                    Disposed(dispX, xRe) && Disposed(dispA, aRe) && !reg.TryGet("re_add", out tmp));
                var xOld = new Xml(1); var aOld = new Animations(xOld);
                var xNew = new Xml(1); var aNew = new Animations(xNew);
                CompanionTypeRegistry.Entry eOld = reg.Add("displace", xOld, aOld);
                CompanionTypeRegistry.Entry eNew = reg.Add("displace", xNew, aNew);
                Check("re-add: WITNESS a different Xml under the same id displaces the unused entry and disposes its pair",
                    !ReferenceEquals(eNew, eOld) && Disposed(dispX, xOld) && reg.TryGet("displace", out tmp) && ReferenceEquals(tmp, eNew));
                reg.Increment(eNew);
                reg.Decrement(eNew);
                Check("re-add: ...and the displacing entry still releases at zero", Disposed(dispX, xNew) && !reg.TryGet("displace", out tmp));

                // --- tray icon promotion (Windows 11 hidden-icons flyout) ---
                Check("absent IsPromoted -> promote", TrayPromotion.ShouldPromote(null));
                Check("IsPromoted=0 is the user hiding it -> leave alone", !TrayPromotion.ShouldPromote(0));
                Check("IsPromoted=1 is already shown -> leave alone", !TrayPromotion.ShouldPromote(1));
                // Two spellings of the SAME path, differing only in case, because that is the property under
                // test. The rename pass broke this by rewriting the mixed-case literal and leaving the
                // lowercase one, so the pair stopped describing one path and the check failed against
                // correct code.
                Check("exact path matches",
                    TrayPromotion.PathMatches(@"C:\P\DesktopAICompanion.exe", @"c:\p\desktopaicompanion.exe"));
                // The machine this shipped from held eight entries all named DesktopAICompanion.exe, so a filename or
                // suffix match would promote some other copy's icon.
                Check("a different copy of the same exe does NOT match",
                    !TrayPromotion.PathMatches(@"D:\build\DesktopAICompanion.exe", @"C:\P\DesktopAICompanion.exe"));
                Check("a packaged {GUID} path does NOT match",
                    !TrayPromotion.PathMatches(@"{6D809377}\WindowsApps\x\DesktopAICompanion.exe", @"C:\P\DesktopAICompanion.exe"));
                Check("null recorded path does NOT match", !TrayPromotion.PathMatches(null, @"C:\P\DesktopAICompanion.exe"));

                string scratch = registryParent + @"\SelfTest\NotifyIconSettings";
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(scratch, false);
                try
                {
                    using (var settings = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(scratch))
                    {
                        string detail;
                        Check("no entry yet -> retry, do not claim success",
                            !TrayPromotion.TryPromoteIn(settings, @"C:\P\DesktopAICompanion.exe", "Pearl", out detail));

                        using (var other = settings.CreateSubKey("111"))
                        {
                            other.SetValue("ExecutablePath", @"D:\other\DesktopAICompanion.exe");
                        }
                        Check("a same-named exe at another path is not mistaken for ours",
                            !TrayPromotion.TryPromoteIn(settings, @"C:\P\DesktopAICompanion.exe", "Pearl", out detail));
                        using (var other = settings.OpenSubKey("111"))
                            Check("...and that other entry is left untouched", other.GetValue("IsPromoted") == null);

                        using (var mine = settings.CreateSubKey("222"))
                        {
                            mine.SetValue("ExecutablePath", @"C:\P\DesktopAICompanion.exe");
                            mine.SetValue("InitialTooltip", "eSheep Desktop Pet");
                        }
                        Check("our entry with IsPromoted absent -> promoted",
                            TrayPromotion.TryPromoteIn(settings, @"C:\P\DesktopAICompanion.exe", "Pearl Desktop Pet", out detail));
                        using (var mine = settings.OpenSubKey("222"))
                        {
                            Check("...IsPromoted written as 1", 1.Equals(mine.GetValue("IsPromoted")));
                            Check("...and the stale cached label corrected",
                                "Pearl Desktop Pet".Equals(mine.GetValue("InitialTooltip") as string));
                        }

                        using (var mine = settings.OpenSubKey("222", true))
                        {
                            mine.SetValue("IsPromoted", 0, Microsoft.Win32.RegistryValueKind.DWord);
                            mine.SetValue("InitialTooltip", "eSheep Desktop Pet");
                        }
                        Check("a deliberately hidden icon settles without a rewrite",
                            TrayPromotion.TryPromoteIn(settings, @"C:\P\DesktopAICompanion.exe", "Ruby Desktop Pet", out detail));
                        using (var mine = settings.OpenSubKey("222"))
                        {
                            Check("...IsPromoted stays 0, the pet does not overrule the user",
                                0.Equals(mine.GetValue("IsPromoted")));
                            // The label is not a user preference, so it is corrected even for an icon the
                            // user keeps hidden -- that is precisely where a wrong label costs them the find.
                            Check("...but the label is still corrected on a hidden icon",
                                "Ruby Desktop Pet".Equals(mine.GetValue("InitialTooltip") as string));
                        }
                    }
                    string noKey;
                    Check("no NotifyIconSettings at all (pre-Win11) settles, never retries",
                        TrayPromotion.TryPromoteIn(null, @"C:\P\DesktopAICompanion.exe", "Pearl", out noKey));
                }
                finally
                {
                    DeleteRegistryScratch(registryParent);
                }

                // --- autostart survives the product rename ---
                // Task Manager's Startup tab shows the registry VALUE NAME, so it had to be renamed with
                // everything else. The old entry does not remove itself and points into the old install
                // directory, so without this it is a startup item that silently fails forever while the
                // Options checkbox reads "off" for someone who had switched it on.
                string startupScratch = registryParent + @"\SelfTest\Run";
                string previousRedirect = Environment.GetEnvironmentVariable("DESKTOP_AI_COMPANION_STARTUP_TEST_KEY");
                Environment.SetEnvironmentVariable("DESKTOP_AI_COMPANION_STARTUP_TEST_KEY", startupScratch);
                try
                {
                    Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(startupScratch, false);
                    using (var run = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(startupScratch))
                        run.SetValue("DesktopPet AI Edition", "\"C:\\old\\path\\DesktopAICompanion.exe\"");
                    Check("a legacy autostart entry still reads as ENABLED after the rename",
                        StartupRegistration.IsEnabled());

                    StartupRegistration.Set(true);
                    using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(startupScratch))
                    {
                        Check("enabling writes the new value name", run.GetValue("Desktop AI Companion") != null);
                        Check("...and removes the legacy one, so the dead entry cannot linger",
                            run.GetValue("DesktopPet AI Edition") == null);
                    }

                    // Disabling has to clear the legacy name too, or the app still starts with Windows from
                    // an entry the user just switched off.
                    using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(startupScratch, true))
                        run.SetValue("DesktopPet AI Edition", "\"C:\\old\\path\\DesktopAICompanion.exe\"");
                    StartupRegistration.Set(false);
                    using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(startupScratch))
                    {
                        Check("disabling clears BOTH names",
                            run.GetValue("Desktop AI Companion") == null &&
                            run.GetValue("DesktopPet AI Edition") == null);
                    }
                    Check("nothing registered reads as disabled", !StartupRegistration.IsEnabled());
                }
                finally
                {
                    Environment.SetEnvironmentVariable("DESKTOP_AI_COMPANION_STARTUP_TEST_KEY", previousRedirect);
                    DeleteRegistryScratch(registryParent);
                }
                // Both scratches are gone; the branded parent key must not have outlived them. "Gone or
                // owned by someone else" rather than "gone", so a future feature that stores something
                // under its owned parent is not failed by a self-test tidying up after itself.
                // An EMPTY survivor is exactly the leak (F290), and this is the line that fails on it.
                using (var parent = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(registryParent, false))
                    Check("registry scratch: an empty Software\\DesktopAICompanion-SelfTest-<run> key does not outlive the self-test",
                        parent == null || parent.SubKeyCount + parent.ValueCount > 0);

                var x2 = new Xml(2); var a2 = new Animations(x2);
                CompanionTypeRegistry.Entry e2 = reg.Add("red_sheep", x2, a2);
                reg.DropIfUnused(e2);
                Check("DropIfUnused disposes an unspawned type", !reg.TryGet("red_sheep", out tmp) && Disposed(dispX, x2));

                var x3 = new Xml(1); var a3 = new Animations(x3);
                CompanionTypeRegistry.Entry e3 = reg.Add("blue_sheep", x3, a3);
                reg.Increment(e3); reg.DropIfUnused(e3);
                Check("DropIfUnused leaves an in-use type alone", reg.TryGet("blue_sheep", out tmp) && !Disposed(dispX, x3));

                reg.DisposeAll();
                Check("DisposeAll disposes remaining pairs", !reg.TryGet("blue_sheep", out tmp) && Disposed(dispX, x3));

                // --- re-staging an id that is already registered ---
                // Displacing an UNREFERENCED entry must free it: nothing else owns that pair, so skipping
                // the dispose leaks it outright.
                var reg2 = new CompanionTypeRegistry();
                var xOldFree = new Xml(1); var aOldFree = new Animations(xOldFree);
                reg2.Add("green_sheep", xOldFree, aOldFree);
                var xNewFree = new Xml(1); var aNewFree = new Animations(xNewFree);
                CompanionTypeRegistry.Entry replacedFree = reg2.Add("green_sheep", xNewFree, aNewFree);
                Check("re-staging disposes a displaced UNREFERENCED pair",
                    Disposed(dispX, xOldFree) && Disposed(dispA, aOldFree));
                Check("re-staging keeps the new pair alive and registered",
                    !Disposed(dispX, xNewFree) && reg2.TryGet("green_sheep", out tmp) && ReferenceEquals(tmp, replacedFree));

                // Displacing an entry that live pets still BORROW must not free it: FormCompanion never disposes
                // its Xml/Animations, so disposing here would pull the sprites out from under a live pet.
                var xOldBusy = new Xml(1); var aOldBusy = new Animations(xOldBusy);
                CompanionTypeRegistry.Entry busy = reg2.Add("orange_sheep", xOldBusy, aOldBusy);
                reg2.Increment(busy);
                var xNewBusy = new Xml(1); var aNewBusy = new Animations(xNewBusy);
                CompanionTypeRegistry.Entry fresh = reg2.Add("orange_sheep", xNewBusy, aNewBusy);
                Check("re-staging does NOT dispose a displaced pair a live pet still borrows",
                    !Disposed(dispX, xOldBusy) && !Disposed(dispA, aOldBusy));

                // The regression this guards: DisposeEntry used to remove by KEY, so the displaced entry
                // reaching zero evicted the NEW entry from the map. A live pet's type then vanished from the
                // registry and the next spawn staged a third duplicate copy of the same pet.
                reg2.Decrement(busy);
                Check("the displaced pair is freed when ITS last pet closes", Disposed(dispX, xOldBusy));
                Check("...without evicting the entry that now owns the id",
                    reg2.TryGet("orange_sheep", out tmp) && ReferenceEquals(tmp, fresh) && !Disposed(dispX, xNewBusy));
                reg2.Increment(fresh); reg2.Decrement(fresh);
                Check("the current entry still disposes normally at zero",
                    !reg2.TryGet("orange_sheep", out tmp) && Disposed(dispX, xNewBusy));
                reg2.DisposeAll();

                // --- the on-screen mix, the single choke point for persistence AND the tray ---
                var xMix = new Xml(1); var aMix = new Animations(xMix);
                var installed = new CompanionTypeRegistry.Entry { Id = "pearl", Xml = xMix, Animations = aMix };
                var preview = new CompanionTypeRegistry.Entry { Id = "preview:abc", IsTransient = true };
                System.Collections.Generic.List<CompanionCountEntry> mix = StartUp.DeriveOnScreenMix(
                    new[] { null, null, preview, installed });
                Check("mix counts active-type pets under \"\" in first-appearance order",
                    mix.Count == 2 && mix[0].Id == "" && mix[0].Count == 2);
                Check("mix counts an installed type under its id", mix[1].Id == "pearl" && mix[1].Count == 1);
                Check("a TRANSIENT (preview) pet never reaches the mix",
                    mix.TrueForAll(e => e.Id.IndexOf("preview", StringComparison.OrdinalIgnoreCase) < 0));
                Check("a screen holding only previews yields an EMPTY mix (nothing to persist)",
                    StartUp.DeriveOnScreenMix(new[] { preview }).Count == 0);
                Check("no pets yields an empty mix", StartUp.DeriveOnScreenMix(new CompanionTypeRegistry.Entry[0]).Count == 0);
                aMix.Dispose(); xMix.Dispose();

                // ---- THE MAGIC ANIMATION IDS MUST NAME SOMETHING THAT EXISTS ----
                // AnimationDrag and AnimationFall defaulted to the literal id 1 and were overwritten only by
                // an animation literally named "drag"/"fall". Nothing requires id 1 to exist: the validator
                // only asks that ids be unique positive integers. A pet numbered from 2 therefore sent
                // GetAnimation(1) down the unknown-id path, which returns a synthetic animation with ID 0,
                // and the next tick's SheepAnimations[0] threw "The given key was not present" -- caught,
                // shown as Fatal Error, and the pet's timer left disabled for the rest of the session.
                //
                // Three cases, because the resolution has three tiers and only the last one cannot fail.
                var xRes = new Xml(1); var aRes = new Animations(xRes);
                aRes.AddAnimation(7, "walk"); aRes.AddAnimation(8, "fall_hard"); aRes.AddAnimation(9, "grabbed");
                aRes.ResolveMagicAnimations();
                Check("a pet numbered from 2 gets a drag id that EXISTS",
                    aRes.SheepAnimations.ContainsKey(aRes.AnimationDrag));
                Check("a pet numbered from 2 gets a fall id that EXISTS",
                    aRes.SheepAnimations.ContainsKey(aRes.AnimationFall));
                Check("fall resolves by NAME when no animation is called exactly \"fall\" (fall_hard)",
                    aRes.AnimationFall == 8);
                aRes.Dispose(); xRes.Dispose();

                // No name to go on at all: it must still land on a real id rather than a hopeful 1.
                var xBare = new Xml(1); var aBare = new Animations(xBare);
                aBare.AddAnimation(4, "one"); aBare.AddAnimation(5, "two");
                aBare.ResolveMagicAnimations();
                Check("with no matching name it falls back to the LOWEST declared id, not the literal 1",
                    aBare.AnimationDrag == 4 && aBare.AnimationFall == 4);
                aBare.Dispose(); xBare.Dispose();

                // And a pet that DOES declare them keeps exactly what the parser chose: this fix must not
                // move behaviour on the pets that were already correct, which is most of them.
                var xOk = new Xml(1); var aOk = new Animations(xOk);
                aOk.AddAnimation(1, "stand"); aOk.AddAnimation(2, "drag"); aOk.AddAnimation(3, "fall");
                aOk.AnimationDrag = 2; aOk.AnimationFall = 3;
                aOk.ResolveMagicAnimations();
                Check("a pet that declares drag and fall is left untouched",
                    aOk.AnimationDrag == 2 && aOk.AnimationFall == 3);
                aOk.Dispose(); xOk.Dispose();

                // ssj-goku's exact shape, which is why the defaults are now -1 rather than 1. It DOES declare
                // "drag" at id 1 and does NOT declare "fall", only fall_short / fall_end1 / fall_fast. With a
                // default of 1 the unset fall id silently pointed at the DRAG pose and looked declared, so no
                // amount of resolving could tell the two apart. Releasing the pet played it hanging.
                var xGoku = new Xml(1); var aGoku = new Animations(xGoku);
                aGoku.AddAnimation(1, "drag"); aGoku.AddAnimation(2, "walk"); aGoku.AddAnimation(5, "fall_short");
                aGoku.AnimationDrag = 1;                   // what the parser sets from the exact name
                aGoku.ResolveMagicAnimations();
                Check("an undeclared fall does NOT resolve to the drag pose just because it is id 1",
                    aGoku.AnimationFall != aGoku.AnimationDrag);
                Check("...it resolves to the animation whose NAME says falling (fall_short)",
                    aGoku.AnimationFall == 5);
                aGoku.Dispose(); xGoku.Dispose();

                // F-A30 (Codex B's review of 0af340b2): the app's own wiring (StartUp.WirePreviewRecords) over a real registry.
                // 64 preview packs each stage a member (recorded in the tick-entry table under its type name, as the pack
                // binding records one), are closed while it is held, then let it go: the table is back at its baseline and no
                // preview record is left. A birth queued for the last of them, whose mapping is gone, still finds its disposed
                // entry through its type's owner, so OpenBornTickPet refuses it.
                {
                    var previewRegistry = new CompanionTypeRegistry();
                    var previews = new Shimeji.TickPreviewPacks();
                    var table = new System.Collections.Generic.Dictionary<string, CompanionTypeRegistry.Entry>(StringComparer.Ordinal);
                    var xInstalled = new Xml(1);
                    CompanionTypeRegistry.Entry installedEntry = previewRegistry.Add("sp-installed", xInstalled, new Animations(xInstalled));
                    previewRegistry.Increment(installedEntry);
                    table["sp-installed"] = installedEntry;
                    StartUp.WirePreviewRecords(previewRegistry, previews, table);
                    CompanionTypeRegistry.Entry lastMember = null;
                    for (int i = 0; i < 64; i++)
                    {
                        string previewId = "preview:selftest-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        var xMember = new Xml(1);
                        CompanionTypeRegistry.Entry member = previewRegistry.Add(previewId + "/0", xMember, new Animations(xMember), true);
                        table["Ball-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = member;
                        previewRegistry.Increment(member);
                        previews.Retire(previewId);
                        previewRegistry.Decrement(member);
                        lastMember = member;
                    }
                    Check("F-A30: 64 preview packs staged, closed and let go leave the tick-entry table at its baseline ("
                        + table.Count + " mapping(s), " + previews.RetiredCount + " preview record(s))",
                        table.Count == 1 && ReferenceEquals(table["sp-installed"], installedEntry) && previews.RetiredCount == 0);
                    CompanionTypeRegistry.Entry born = StartUp.EntryForBirth(table, "Ball-63", lastMember);
                    Check("F-A30: a birth queued for a preview whose mapping is gone finds its disposed entry and is refused",
                        born != null && ReferenceEquals(born, lastMember) && born.Animations == null);
                    previewRegistry.DisposeAll();
                }

                if (ok) sb.AppendLine("PASS: CompanionTypeRegistry lifetime self-test.");
            }
            catch (Exception ex) { ok = false; sb.AppendLine("EXC: " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                // The leak assertion above must observe a broken tidy-up before this safety net runs.
                // In particular, the F290 mutation still fails but cannot orphan its unique test root.
                try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(registryParent, false); }
                catch (Exception ex) { ok = false; sb.AppendLine("EXC: registry scratch final cleanup: " + ex.GetType().Name + ": " + ex.Message); }
            }

            sb.AppendLine(ok ? "RESULT=PASS" : "RESULT=FAIL");
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "dp-pettyperegistry-selftest.txt"), sb.ToString()); } catch { }
            Console.Out.Write(sb.ToString());   // the gate's red-run diagnostics read stdout (F348)
            return ok;
        }

        /// <summary>
        /// Remove this run's scratch INCLUDING the private parent CreateSubKey creates on the way.
        /// The old shared Software\DesktopAICompanion\SelfTest tree collided across mutation workers;
        /// this parent is now a GUID sibling, never the shared product-branded or installer root.
        /// Deleting only SelfTest would still leak an empty parent (F290). The same empty-parent
        /// assertion and mutation guard remain, followed by an outer owned-root safety-net cleanup.
        /// </summary>
        private static void DeleteRegistryScratch(string parent)
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(parent + @"\SelfTest", false);
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(parent, false))
                {
                    if (key == null || key.SubKeyCount != 0 || key.ValueCount != 0) return;
                }
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(parent, false);
            }
            catch (Exception) { }
        }
    }

    /// <summary>
    /// In-process port of the reflection half of tests\runtime-hardening-selftest.ps1 (the animation/
    /// geometry/runtime-limit invariants). Runs as the --hardening-selftest flag. AnimationRuntimeLimits
    /// (public static math) is called directly; non-public members are exercised by reflection over this
    /// assembly, mirroring the original harness exactly. The source-text invariant checks remain in the
    /// PowerShell script (they read .cs files, which the shipped app cannot).
    /// </summary>
    internal static class RuntimeHardeningSelfTest
    {
        // The ride group's cloaked probe (DWMWA_CLOAK, 13). DesktopWindows reads the cloak and nothing in the app sets one.
        [System.Runtime.InteropServices.DllImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")]
        private static extern int RideDwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        public static bool Run()
        {
            var sb = new StringBuilder();
            bool ok = true;
            void Check(string name, bool cond) { sb.AppendLine((cond ? "PASS: " : "FAIL: ") + name); if (!cond) ok = false; }
            void CheckRejects(string name, Action action)
            {
                try { action(); Check(name, false); }
                catch (Exception ex)
                {
                    Exception inner = ex;
                    while (inner.InnerException != null) inner = inner.InnerException;
                    Check(name, inner is InvalidDataException);
                }
            }
            RemoteCatalog OneEntryCatalog(string id)
            {
                var catalog = new RemoteCatalog();
                catalog.Pets.Add(new CatalogCompanion { Id = id, Name = id, Sha256 = new string('0', 64) });
                return catalog;
            }
            // The counterpart CheckRejects always needed and never had. Without it the only way to
            // assert "this input is accepted" was to invoke and then Check(name, true) -- a literal
            // true, which prints PASS forever even if the invocation above it is deleted. The
            // assertion could not fail; only the whole suite could, via the outer catch.
            void CheckAccepts(string name, Action action)
            {
                try { action(); Check(name, true); }
                catch (Exception ex)
                {
                    Exception inner = ex;
                    while (inner.InnerException != null) inner = inner.InnerException;
                    Check(name + " -- threw " + inner.GetType().Name + ": " + inner.Message, false);
                }
            }

            Assembly asm = typeof(RuntimeHardeningSelfTest).Assembly;
            const BindingFlags PubInstance = BindingFlags.Public | BindingFlags.Instance;
            const BindingFlags NpStatic = BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags NpInstance = BindingFlags.NonPublic | BindingFlags.Instance;
            Type[] TryReadXmlSignature = new[] { typeof(string), typeof(string).MakeByRefType() };

            // ISOLATE THE DATA ROOT (RA-259), as --module-host-selftest does (F345): the freshness block below
            // creates and deletes a probe companion in the WRITABLE LIBRARY, which until 2026-10-01 was the gate
            // exe's own data\ (or the user's live library when the flag was run against an installed exe).
            // AppPaths resolves on first touch and nothing above touches it; the assertion keeps that checkable.
            string dataRootScratch = null;
            string previousDataRoot = null;
            bool dataRootRedirected = false;
            try
            {
                dataRootScratch = Plugins.SelfTestScratch.Create("hardening-data");
                previousDataRoot = Environment.GetEnvironmentVariable(AppPaths.DataRootOverrideEnvironmentVariable);
                Environment.SetEnvironmentVariable(AppPaths.DataRootOverrideEnvironmentVariable, dataRootScratch);
                dataRootRedirected = true;
                Check("hardening: the data root is isolated for this run (the freshness probe lands under scratch, not in a real library)",
                    AppPaths.IsDataRootOverridden && Plugins.ModuleHostSelfTest.SamePath(AppPaths.DataRoot, dataRootScratch));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC: data-root isolation: " + ex.GetType().Name + ": " + ex.Message);
            }

            try
            {
                // ---- AnimationRuntimeLimits: direct calls (public static math) ----
                Check("no-repeat total steps", AnimationRuntimeLimits.CalculateTotalSteps(3, 1, 0) == 3);
                Check("repeat total steps", AnimationRuntimeLimits.CalculateTotalSteps(3, 1, 1) == 5);
                Check("repeat clamp", AnimationRuntimeLimits.CalculateTotalSteps(3, 1, int.MaxValue) == 2003);
                Check("total-step cap", AnimationRuntimeLimits.CalculateTotalSteps(16384, 0, 1000) == 1000000);
                Check("one-frame last step", AnimationRuntimeLimits.LastStepIndex(1) == 0);
                Check("multi-frame last step", AnimationRuntimeLimits.LastStepIndex(5) == 4);
                Check("one-frame interpolation divisor", AnimationRuntimeLimits.InterpolationSteps(1) == 1);
                Check("endpoint interpolation divisor", AnimationRuntimeLimits.InterpolationSteps(5) == 4);

                var frames = new int[5];
                for (int i = 0; i < 5; i++) frames[i] = AnimationRuntimeLimits.SequenceFrameIndex(i, 3, 1);
                Check("repeat-from frame order", string.Join(",", frames) == "0,1,2,1,2");

                Check("negative coordinate clamp", AnimationRuntimeLimits.ClampLocalPosition((long)int.MinValue, 1920) == -8192);
                Check("positive coordinate clamp", AnimationRuntimeLimits.ClampLocalPosition((long)int.MaxValue, 1920) == 10112);
                Check("normal mirror arithmetic", AnimationRuntimeLimits.MirrorLocalX(100, 1920, 64) == 1756);

                int rightParent = AnimationRuntimeLimits.MirrorLocalX(100, 1920, 64);
                int canonParent = AnimationRuntimeLimits.CanonicalParentX(rightParent, true, 1920, 64);
                Check("flipped parent is canonicalized before child expression evaluation", canonParent == 100);
                int leftChild = canonParent + 64 + 10;
                int rightChild = AnimationRuntimeLimits.MirrorLocalX(leftChild, 1920, 32);
                Check("child placement has left-right symmetry with one full-screen mirror", leftChild + rightChild == 1888);

                Check("overflow-safe mirror arithmetic", AnimationRuntimeLimits.MirrorLocalX(int.MinValue, 1920, 64) == 10112);
                Check("maximum monitor extent never wraps", AnimationRuntimeLimits.ClampLocalPosition((long)int.MaxValue + 1L, int.MaxValue) == int.MaxValue);
                Check("maximum-width mirror never wraps", AnimationRuntimeLimits.MirrorLocalX(-100, int.MaxValue, 0) == int.MaxValue);
                Check("positive infinite virtual coordinate clamps", AnimationRuntimeLimits.ClampVirtualPosition(double.PositiveInfinity, int.MaxValue, int.MaxValue) == (double)int.MaxValue);

                Check("first absolute clipping cut", AnimationRuntimeLimits.ClipCut(14.0, 64) == 14);
                Check("second absolute clipping cut", AnimationRuntimeLimits.ClipCut(24.0, 64) == 24);
                Check("first visible clipping extent", 64 - AnimationRuntimeLimits.ClipCut(14.0, 64) == 50);
                Check("second visible clipping extent is not cumulative", 64 - AnimationRuntimeLimits.ClipCut(24.0, 64) == 40);
                Check("large positive clipping jump clamps to full extent", AnimationRuntimeLimits.ClipCut(32768.0, 64) == 64);
                Check("negative clipping amount is ignored", AnimationRuntimeLimits.ClipCut(-32768.0, 64) == 0);
                // ClipCut has no notion of which edge is cut, so a "bottom" case with the same arguments as the
                // "second absolute" one above could never fail on its own. The slot now pins the one behaviour
                // nothing else did: a fractional amount rounds UP to a whole pixel (F291).
                Check("fractional clipping amount rounds up", AnimationRuntimeLimits.ClipCut(23.2, 64) == 24);
                Check("simultaneous horizontal cuts retain viewport slice", 40 - AnimationRuntimeLimits.ClipCut(10.0, 40) - AnimationRuntimeLimits.ClipCut(10.0, 40) == 20);
                Check("positive form coordinate saturation", AnimationRuntimeLimits.ClampFormCoordinate(double.PositiveInfinity) == int.MaxValue);
                Check("negative form coordinate saturation", AnimationRuntimeLimits.ClampFormCoordinate(double.NegativeInfinity) == int.MinValue);

                Check("exact full left cut is outside", AnimationRuntimeLimits.IsSpriteFullyOutside(-64.0, 100.0, 64, 64, 0, 0, 1920, 1080));
                Check("exact full right cut is outside", AnimationRuntimeLimits.IsSpriteFullyOutside(1920.0, 100.0, 64, 64, 0, 0, 1920, 1080));
                Check("exact full top cut is outside", AnimationRuntimeLimits.IsSpriteFullyOutside(100.0, -64.0, 64, 64, 0, 0, 1920, 1080));
                Check("exact full bottom cut is outside", AnimationRuntimeLimits.IsSpriteFullyOutside(100.0, 1080.0, 64, 64, 0, 0, 1920, 1080));
                Check("one-pixel inward slice remains visible", !AnimationRuntimeLimits.IsSpriteFullyOutside(-63.0, 100.0, 64, 64, 0, 0, 1920, 1080));
                Check("extreme monitor edge arithmetic does not wrap", AnimationRuntimeLimits.IsSpriteFullyOutside(4294967294.0, 4294967294.0, 64, 64, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue));

                // ---- TValue evaluator ownership + scale isolation + weight + sprite budget (reflection) ----
                Type xmlT = asm.GetType("DesktopAICompanion.Xml", true);
                Type tvalueT = asm.GetType("DesktopAICompanion.TValue", true);
                Type animT = asm.GetType("DesktopAICompanion.Animations", true);
                MethodInfo xmlDispose = Require(xmlT.GetMethod("Dispose", PubInstance), "Xml.Dispose()");
                object xmlOne = Activator.CreateInstance(xmlT, new object[] { 1 });
                object xmlTwo = Activator.CreateInstance(xmlT, new object[] { 2 });
                try
                {
                    MethodInfo compute = Require(xmlT.GetMethod("GetXMLCompute", PubInstance), "Xml.GetXMLCompute()");
                    object valueOne = compute.Invoke(xmlOne, new object[] { "scale", "ownership-one" });
                    object valueTwo = compute.Invoke(xmlTwo, new object[] { "scale", "ownership-two" });
                    FieldInfo evaluator = Require(tvalueT.GetField("Evaluator", NpInstance), "TValue.Evaluator (field)");
                    Check("first TValue evaluator ownership", ReferenceEquals(xmlOne, evaluator.GetValue(valueOne)));
                    Check("second TValue evaluator ownership", ReferenceEquals(xmlTwo, evaluator.GetValue(valueTwo)));
                    MethodInfo getRaw = Require(tvalueT.GetMethod("GetRawValue", PubInstance), "TValue.GetRawValue()");
                    Check("first evaluator scale isolation", (int)getRaw.Invoke(valueOne, new object[] { -1 }) == 1);
                    Check("second evaluator scale isolation", (int)getRaw.Invoke(valueTwo, new object[] { -1 }) == 2);

                    object animations = Activator.CreateInstance(animT, new object[] { xmlOne });
                    try
                    {
                        MethodInfo nextWeight = Require(animT.GetMethod("NextWeight", NpInstance), "Animations.NextWeight()");
                        long upper = (long)int.MaxValue + 1L;
                        bool inRange = true;
                        for (int i = 0; i < 2048; i++)
                        {
                            long sample = Convert.ToInt64(nextWeight.Invoke(animations, new object[] { upper }));
                            if (sample < 0 || sample >= upper) { inRange = false; break; }
                        }
                        Check("weight selection above int.MaxValue", inRange);
                    }
                    finally { Require(animT.GetMethod("Dispose", PubInstance), "Animations.Dispose()").Invoke(animations, new object[0]); }

                    MethodInfo validateBudget = Require(xmlT.GetMethod("ValidateSpriteBudget", NpStatic), "Xml.ValidateSpriteBudget()");
                    CheckAccepts("exact sprite pixel budget accepted",
                        () => validateBudget.Invoke(null, new object[] { 32, 32, 128, 128 }));
                    CheckRejects("oversized generated-frame count rejected", () => validateBudget.Invoke(null, new object[] { 41, 25, 1, 1 }));
                    CheckRejects("oversized generated-pixel budget rejected", () => validateBudget.Invoke(null, new object[] { 32, 32, 256, 256 }));
                    // The pixel budget IS the memory budget (N-audit-1106-255): ValidateSpriteBudget's own 64 MiB check
                    // sat after the pixel check and could never fire, so it went, and the two constants are held together
                    // here instead. A pixel cap raised past the memory budget fails this line rather than a user's load.
                    long budgetPixels = Convert.ToInt64(Require(xmlT.GetField("MaximumGeneratedPixels", NpStatic), "Xml.MaximumGeneratedPixels").GetRawConstantValue());
                    long budgetBytes = Convert.ToInt64(Require(xmlT.GetField("MaximumGeneratedBytes", NpStatic), "Xml.MaximumGeneratedBytes").GetRawConstantValue());
                    long bytesPerPixel = Convert.ToInt64(Require(xmlT.GetField("GeneratedBytesPerPixel", NpStatic), "Xml.GeneratedBytesPerPixel").GetRawConstantValue());
                    Check("the sprite pixel budget stays inside the frames' memory budget (" + budgetPixels + " pixels at " + bytesPerPixel +
                        " bytes against " + budgetBytes + " bytes)",
                        budgetPixels > 0 && bytesPerPixel == 4 && budgetPixels * bytesPerPixel <= budgetBytes);
                }
                finally
                {
                    xmlDispose.Invoke(xmlOne, new object[0]);
                    xmlDispose.Invoke(xmlTwo, new object[0]);
                }

                // ---- bundled pet decodes at 4x within budgets (reflection) ----
                Type resourcesT = asm.GetType("DesktopAICompanion.Properties.Resources", true);
                PropertyInfo animProp = Require(resourcesT.GetProperty("animations", NpStatic), "Properties.Resources.animations");
                string bundledXml = (string)animProp.GetValue(null, new object[0]);
                object scaledXml = Activator.CreateInstance(xmlT, new object[] { 4 });
                try
                {
                    // By parameter list: an unqualified lookup is ambiguous the moment a second overload exists.
                    MethodInfo tryRead = Require(xmlT.GetMethod("TryReadXml", PubInstance, null, TryReadXmlSignature, null), "Xml.TryReadXml(string, out string)");
                    Check("bundled pet decodes at requested 4x scale", (bool)tryRead.Invoke(scaledXml, new object[] { bundledXml, null }));
                    // Public OR non-public (RA-255): the NonPublic-only lookup made a visibility widening of
                    // SpriteCount abort the whole suite as a missing member.
                    PropertyInfo spriteCountP = Require(xmlT.GetProperty("SpriteCount", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public), "Xml.SpriteCount (property)");
                    int spriteCount = (int)spriteCountP.GetValue(scaledXml, new object[0]);
                    Check("bundled pet generated-frame budget", spriteCount <= 1024);
                    long sw = Convert.ToInt64(MemberValue(xmlT, scaledXml, "spriteWidth"));
                    long sh = Convert.ToInt64(MemberValue(xmlT, scaledXml, "spriteHeight"));
                    Check("bundled pet generated-pixel budget", ((long)spriteCount * sw * sh) <= (16L * 1024L * 1024L));

                    // The visible-pixel scanner behind border contact, the drag grab point and the
                    // speech-bubble anchor of every converted pet. SpriteBounds shipped its own two-case
                    // self-test, and nothing called it: HISTORY-pre-1.0.0.md records it passing once, by
                    // hand, at authoring time, and no flag reached it since (F304). Run here, so a broken
                    // scan fails a gate instead of misplacing every converted pet's turns.
                    string spriteBoundsDetail;
                    bool spriteBoundsOk = SpriteBounds.SelfTest(out spriteBoundsDetail);
                    Check(spriteBoundsOk ? spriteBoundsDetail : "sprite visible-bounds: " + spriteBoundsDetail, spriteBoundsOk);
                }
                finally { xmlDispose.Invoke(scaledXml, new object[0]); }

                // ---- bundled pet honours a SUB-1 scale (the size slider going below 1x) ----
                object oneXxml = Activator.CreateInstance(xmlT, new object[] { 1.0 });
                object halfXml = Activator.CreateInstance(xmlT, new object[] { 0.5 });
                try
                {
                    MethodInfo tryRead2 = Require(xmlT.GetMethod("TryReadXml", PubInstance, null, TryReadXmlSignature, null), "Xml.TryReadXml(string, out string)");
                    tryRead2.Invoke(oneXxml, new object[] { bundledXml, null });
                    tryRead2.Invoke(halfXml, new object[] { bundledXml, null });
                    long w1 = Convert.ToInt64(MemberValue(xmlT, oneXxml, "spriteWidth"));
                    long wHalf = Convert.ToInt64(MemberValue(xmlT, halfXml, "spriteWidth"));
                    Check("sub-1 scale shrinks the frame below 1x", wHalf >= 1 && wHalf < w1);
                    Check("0.5x is about half the 1x width", System.Math.Abs(wHalf * 2 - w1) <= 2);
                    Check("sub-1 keeps the 'scale' expression integer >= 1",
                        (int)Require(xmlT.GetProperty("ScaleFactor", PubInstance), "Xml.ScaleFactor (property)").GetValue(halfXml, null) == 1);
                }
                finally { xmlDispose.Invoke(oneXxml, new object[0]); xmlDispose.Invoke(halfXml, new object[0]); }

                // ---- speech bubble yields/restores topmost around fullscreen, once per change and never activating ----
                // N-cli-model-effort-16: the pet calls SetFullscreenSuppressed(true) on every tick while its monitor
                // is blocked, and the bubble ran Form.TopMost's setter each time, whose SetWindowPos carries no
                // SWP_NOACTIVATE. Typed calls rather than reflection: the seam has to be assigned in this assembly.
                // Form.TopMost is checked FIRST, before the window has a handle, because with a handle WinForms'
                // setter would make the very activating call this guards against: a build that sets it fails here
                // and the window is never created. Then the handle is created (never shown) and the z-order goes
                // through the seam, which records each call instead of making it: five suppress calls are one
                // NOTOPMOST change, five restores one TOPMOST change, each with no move, no size and SWP_NOACTIVATE;
                // the raise before a remark is one more, and nothing while stood down. Then the same changes for
                // real, only with flags that cannot activate: the window's own WS_EX_TOPMOST bit follows. Activation
                // itself is not observed: proving such a check can fail would mean activating a window on the
                // machine running this, so the flags and the absence of Form.TopMost are what is asserted, and the
                // source invariant in runtime-hardening-selftest.ps1 keeps FormSpeech off Form.TopMost entirely.
                var speech = new FormSpeech();
                try
                {
                    speech.SetFullscreenSuppressed(true);
                    speech.SetFullscreenSuppressed(false);
                    bool neverTopMostProperty = !speech.TopMost;
                    Check("speech bubble never sets Form.TopMost, whose setter activates the window", neverTopMostProperty);
                    if (neverTopMostProperty)
                    {
                        var zOrder = new System.Collections.Generic.List<string>();
                        uint lastFlags = 0;
                        speech.ZOrderForSelfTest = delegate (IntPtr window, IntPtr insertAfter, uint flags)
                        {
                            lastFlags = flags;
                            zOrder.Add((insertAfter == FormSpeech.HwndTopMost ? "topmost" : insertAfter == FormSpeech.HwndNoTopMost ? "notopmost" : "other") +
                                       ((flags & FormSpeech.SwpNoActivate) != 0 ? "/noactivate" : "/ACTIVATES") +
                                       ((flags & (FormSpeech.SwpNoMove | FormSpeech.SwpNoSize)) == (FormSpeech.SwpNoMove | FormSpeech.SwpNoSize) ? "" : "/MOVES"));
                            return true;
                        };
                        IntPtr speechHandle = speech.Handle;
                        Check("speech bubble is created topmost by its own style", (SpeechExStyle(speechHandle) & FormSpeech.WsExTopMost) != 0);
                        // Each step starts from an empty record, so one broken rule fails its own line only.
                        zOrder.Clear();
                        for (int i = 0; i < 5; i++) speech.SetFullscreenSuppressed(true);
                        Check("speech bubble yields to fullscreen with one z-order change that does not activate, calls=" + string.Join(",", zOrder),
                            zOrder.Count == 1 && zOrder[0] == "notopmost/noactivate");
                        zOrder.Clear();
                        speech.RaiseForShow();
                        Check("speech bubble is not raised for a remark while stood down, calls=" + string.Join(",", zOrder), zOrder.Count == 0);
                        zOrder.Clear();
                        for (int i = 0; i < 5; i++) speech.SetFullscreenSuppressed(false);
                        Check("speech bubble restores topmost after fullscreen with one z-order change that does not activate, calls=" + string.Join(",", zOrder),
                            zOrder.Count == 1 && zOrder[0] == "topmost/noactivate");
                        zOrder.Clear();
                        speech.RaiseForShow();
                        Check("speech bubble is raised to the top of the topmost band before a remark, without activating, calls=" + string.Join(",", zOrder),
                            zOrder.Count == 1 && zOrder[0] == "topmost/noactivate");

                        // The real calls, only with flags that cannot activate: a mutant that dropped SWP_NOACTIVATE has
                        // already failed above, and must not activate a window on the machine running this.
                        speech.ZOrderForSelfTest = null;
                        if ((lastFlags & FormSpeech.SwpNoActivate) != 0)
                        {
                            speech.SetFullscreenSuppressed(true);
                            bool yieldedForReal = (SpeechExStyle(speechHandle) & FormSpeech.WsExTopMost) == 0;
                            speech.SetFullscreenSuppressed(false);
                            bool restoredForReal = (SpeechExStyle(speechHandle) & FormSpeech.WsExTopMost) != 0;
                            Check("speech bubble's real z-order follows the policy, yielded=" + yieldedForReal + " restored=" + restoredForReal,
                                yieldedForReal && restoredForReal);
                        }
                        else sb.AppendLine("NOTE: the real z-order leg was not run, because the recorded flags would activate a window");

                        // A handle created while stood down (or re-created then) comes up below the game, not above it.
                        var speechMidStandDown = new FormSpeech();
                        try
                        {
                            speechMidStandDown.SetFullscreenSuppressed(true);
                            Check("speech bubble created while stood down is not created topmost",
                                (SpeechExStyle(speechMidStandDown.Handle) & FormSpeech.WsExTopMost) == 0);
                        }
                        finally { speechMidStandDown.Dispose(); }
                    }
                    else sb.AppendLine("NOTE: the bubble's z-order checks were not run, because a window whose Form.TopMost is set would be activated when its handle is created");
                }
                finally { speech.Dispose(); }

                // ---- the pet's stand-down z-order: once per change and never activating (N-host-fixes-02) ----
                // The bubble's shape above, on FormCompanion's two stand-down changes. The decision is pure and checked
                // first. Then a bare pet form (the constructor the child checks below use) gets a window, but only once
                // its Form.TopMost is seen clear BEFORE it has one (N-followups-01, lane feature/followups2: the Designer
                // no longer sets the flag): WinForms' CreateHandle re-runs the activating setter for a form whose flag is
                // set, so a build whose pet sets it fails there and no pet window is created. Its own CreateParams make
                // the window topmost by style. Its z-order then goes through the seam, which records each call and makes
                // it for real only with flags that cannot activate. Last, the clear branch runs on a second bare form
                // that never gets a window: the old `if (!TopMost) TopMost = true;` only writes WinForms' flag there, no
                // window and no call, and the check sees the flag change.
                IntPtr petInsertAfter;
                bool petDownFromTop = FormCompanion.StandDownZOrder(true, true, out petInsertAfter);
                bool petDownBelowBand = petInsertAfter == FormSpeech.HwndNoTopMost;
                bool petDownAlready = FormCompanion.StandDownZOrder(true, false, out petInsertAfter);
                bool petBackToTop = FormCompanion.StandDownZOrder(false, false, out petInsertAfter);
                bool petBackTopBand = petInsertAfter == FormSpeech.HwndTopMost;
                bool petBackAlready = FormCompanion.StandDownZOrder(false, true, out petInsertAfter);
                Check("pet stand-down: a z-order change is made only when the window's topmost bit is not yet the stand-down's, " +
                      "down=" + petDownFromTop + "/" + petDownAlready + " back=" + petBackToTop + "/" + petBackAlready,
                    petDownFromTop && petDownBelowBand && !petDownAlready && petBackToTop && petBackTopBand && !petBackAlready);
                Check("pet stand-down: its z-order call neither moves, sizes nor activates the pet, flags=0x" +
                      FormCompanion.ZOrderFlags.ToString("X", System.Globalization.CultureInfo.InvariantCulture),
                    FormCompanion.ZOrderFlags == (FormSpeech.SwpNoMove | FormSpeech.SwpNoSize | FormSpeech.SwpNoActivate));

                var standDownPet = new FormCompanion();
                try
                {
                    bool petFlagClear = !standDownPet.TopMost;
                    Check("pet z-order: a new pet form's Form.TopMost is clear, so WinForms never runs its activating setter for it nor focuses it as it shows",
                        petFlagClear);
                    if (standDownPet.IsHandleCreated)
                        Check("pet stand-down: a bare pet form has no window until its check creates one", false);
                    else if (!petFlagClear)
                        sb.AppendLine("NOTE: the pet's z-order checks were not run, because a window whose Form.TopMost is set would be activated when its handle is created");
                    else
                    {
                        var petZOrder = new System.Collections.Generic.List<string>();
                        standDownPet.ZOrderForSelfTest = delegate (IntPtr window, IntPtr insertAfter, uint flags)
                        {
                            bool cannotActivate = (flags & FormSpeech.SwpNoActivate) != 0;
                            petZOrder.Add((insertAfter == FormSpeech.HwndTopMost ? "topmost" : insertAfter == FormSpeech.HwndNoTopMost ? "notopmost" : "other") +
                                          (cannotActivate ? "/noactivate" : "/ACTIVATES"));
                            return cannotActivate && PetSetWindowPos(window, insertAfter, 0, 0, 0, 0, flags);
                        };
                        IntPtr petHandle = standDownPet.Handle;
                        bool petCreatedTopMost = (SpeechExStyle(petHandle) & FormSpeech.WsExTopMost) != 0;
                        for (int i = 0; i < 5; i++) standDownPet.ApplyStandDownZOrder(true);
                        bool petYielded = (SpeechExStyle(petHandle) & FormSpeech.WsExTopMost) == 0;
                        Check("pet stand-down: five blocked ticks are one change below the topmost band that does not activate, created topmost=" +
                              petCreatedTopMost + " yielded=" + petYielded + " calls=" + string.Join(",", petZOrder),
                            petCreatedTopMost && petYielded && petZOrder.Count == 1 && petZOrder[0] == "notopmost/noactivate");
                        petZOrder.Clear();
                        for (int i = 0; i < 5; i++) standDownPet.ApplyStandDownZOrder(false);
                        bool petRestored = (SpeechExStyle(petHandle) & FormSpeech.WsExTopMost) != 0;
                        Check("pet stand-down: coming back is one change to the top of the topmost band that does not activate, restored=" +
                              petRestored + " calls=" + string.Join(",", petZOrder),
                            petRestored && petZOrder.Count == 1 && petZOrder[0] == "topmost/noactivate");

                        // ---- lane feature/followups2: every other topmost write, off Form.TopMost (N-followups-01) ----
                        // Play's spawn, the per-animation raise, a grab and the tray click's TopMostSheeps all go through
                        // ApplyTopMost now. Each is a RAISE as well as a state, as the setter's call was, so it is made
                        // when the window is topmost already: two raises are two calls. Then a write below the band and
                        // back, for real through the seam: the window's own bit follows each, and Form.TopMost stays clear.
                        petZOrder.Clear();
                        standDownPet.ApplyTopMost(true);
                        standDownPet.ApplyTopMost(true);
                        Check("pet z-order: each raise to the top of the topmost band is one call that does not activate, made even when the pet is topmost already, calls=" +
                              string.Join(",", petZOrder),
                            petZOrder.Count == 2 && petZOrder[0] == "topmost/noactivate" && petZOrder[1] == "topmost/noactivate");
                        petZOrder.Clear();
                        standDownPet.ApplyTopMost(false);
                        bool petLowered = (SpeechExStyle(petHandle) & FormSpeech.WsExTopMost) == 0;
                        standDownPet.ApplyTopMost(true);
                        bool petRaised = (SpeechExStyle(petHandle) & FormSpeech.WsExTopMost) != 0;
                        Check("pet z-order: a write below the topmost band and back is one call each that does not activate, and the window follows, lowered=" +
                              petLowered + " raised=" + petRaised + " calls=" + string.Join(",", petZOrder),
                            petLowered && petRaised && petZOrder.Count == 2 && petZOrder[0] == "notopmost/noactivate" && petZOrder[1] == "topmost/noactivate");
                        Check("pet z-order: WITNESS none of the writes above set Form.TopMost", !standDownPet.TopMost);
                    }
                }
                finally { standDownPet.Dispose(); }

                // A pet whose policy is below the topmost band when its window is made is created without WS_EX_TOPMOST,
                // as the bubble is mid-stand-down: the write before the window exists records the policy and calls
                // nothing, and CreateParams reads it. Form.TopMost is seen clear first, for the reason above.
                var lowPet = new FormCompanion();
                try
                {
                    if (lowPet.TopMost || lowPet.IsHandleCreated)
                        Check("pet z-order: a bare pet form has Form.TopMost clear and no window until its check creates one", false);
                    else
                    {
                        int lowCalls = 0;
                        lowPet.ZOrderForSelfTest = delegate { lowCalls++; return true; };
                        lowPet.ApplyTopMost(false);
                        bool lowCreatedTopMost = (SpeechExStyle(lowPet.Handle) & FormSpeech.WsExTopMost) != 0;
                        Check("pet z-order: a pet window made while its policy is below the topmost band is not created topmost, and nothing was called before it existed, created topmost=" +
                              lowCreatedTopMost + " calls=" + lowCalls,
                            !lowCreatedTopMost && lowCalls == 0);
                    }
                }
                finally { lowPet.Dispose(); }

                var clearingPet = new FormCompanion();
                try
                {
                    if (clearingPet.IsHandleCreated)
                        Check("pet stand-down: a bare pet form has no window until its check creates one", false);
                    else
                    {
                        FieldInfo petMarker = Require(typeof(FormCompanion).GetField("hwndFullscreenWindow", NpInstance), "FormCompanion.hwndFullscreenWindow (field)");
                        petMarker.SetValue(clearingPet, new IntPtr(1));
                        Require(typeof(FormCompanion).GetMethod("ClearFullscreenStandDown", NpInstance), "FormCompanion.ClearFullscreenStandDown()")
                            .Invoke(clearingPet, new object[0]);
                        Check("pet stand-down: leaving it clears the marker and never writes Form.TopMost, whose setter activates the pet",
                            (IntPtr)petMarker.GetValue(clearingPet) == IntPtr.Zero && !clearingPet.TopMost && !clearingPet.IsHandleCreated);
                    }
                }
                finally { clearingPet.Dispose(); }

                // ---- FormCompanion.ChildBudget per-root + process-global caps, reuse, prune (reflection) ----
                Type formT = asm.GetType("DesktopAICompanion.FormCompanion", true);
                Type budgetT = Require(formT.GetNestedType("ChildBudget", BindingFlags.NonPublic), "FormCompanion.ChildBudget (nested type)");
                MethodInfo tryAcquire = Require(budgetT.GetMethod("TryAcquire", PubInstance), "ChildBudget.TryAcquire()");
                MethodInfo release = Require(budgetT.GetMethod("Release", PubInstance), "ChildBudget.Release()");
                FieldInfo activeF = Require(budgetT.GetField("active", NpInstance), "ChildBudget.active (field)");

                object[] budgets = { Activator.CreateInstance(budgetT, true), Activator.CreateInstance(budgetT, true), Activator.CreateInstance(budgetT, true) };
                int[] held = { 0, 0, 0 };
                try
                {
                    for (int i = 0; i < 32; i++) { if (!(bool)tryAcquire.Invoke(budgets[0], new object[0])) throw new Exception("first root stopped at " + i); held[0]++; }
                    Check("per-root child cap", !(bool)tryAcquire.Invoke(budgets[0], new object[0]));
                    for (int i = 0; i < 32; i++) { if (!(bool)tryAcquire.Invoke(budgets[1], new object[0])) throw new Exception("process stopped at " + (i + 32)); held[1]++; }
                    Check("process-global child cap", !(bool)tryAcquire.Invoke(budgets[2], new object[0]));
                    release.Invoke(budgets[0], new object[0]); held[0]--;
                    Check("released global child slot reusable", (bool)tryAcquire.Invoke(budgets[2], new object[0])); held[2]++;
                }
                finally
                {
                    for (int b = 0; b < budgets.Length; b++) while (held[b] > 0) { release.Invoke(budgets[b], new object[0]); held[b]--; }
                }

                object parentForm = null;
                object pruneBudget = Activator.CreateInstance(budgetT, true);
                var disposedChildren = new System.Collections.Generic.List<IDisposable>();
                try
                {
                    parentForm = Activator.CreateInstance(formT);
                    FieldInfo childsF = Require(formT.GetField("childs", NpInstance), "FormCompanion.childs (field)");
                    var childs = (System.Collections.IList)childsF.GetValue(parentForm);
                    ConstructorInfo childCtor = null;
                    foreach (ConstructorInfo c in formT.GetConstructors(NpInstance)) if (c.GetParameters().Length == 8) { childCtor = c; break; }
                    if (childCtor == null) throw new Exception("private 8-arg child FormCompanion constructor not found");

                    for (int i = 0; i < 2; i++)
                    {
                        if (!(bool)tryAcquire.Invoke(pruneBudget, new object[0])) throw new Exception("unable to reserve child slot " + i);
                        object child = childCtor.Invoke(new object[] { null, null, parentForm, Point.Empty, false, 0, 1, pruneBudget });
                        childs.Add(child);
                        ((IDisposable)child).Dispose();
                        disposedChildren.Add((IDisposable)child);
                    }

                    Require(formT.GetMethod("PruneClosedChildren", NpInstance), "FormCompanion.PruneClosedChildren()").Invoke(parentForm, new object[0]);
                    Check("adjacent disposed children pruned once", childs.Count == 0);
                    Check("disposed-child budget slots released", (int)activeF.GetValue(pruneBudget) == 0);
                }
                finally
                {
                    foreach (IDisposable child in disposedChildren) { try { child.Dispose(); } catch { } }
                    if (parentForm != null) { try { ((IDisposable)parentForm).Dispose(); } catch { } }
                    int activeSlots = (int)activeF.GetValue(pruneBudget);
                    while (activeSlots-- > 0) release.Invoke(pruneBudget, new object[0]);
                }

                // ---- ReadBoundedPetXml: BOM decode (reflection) ----
                // The oversize rejection was asserted here too, type-only, and again at the drop-read block
                // further down with its message; each streamed a 12 MiB+1 zero-filled file through a 4 KB
                // FileStream per run, so the richer one stays and this one is gone (RA-256).
                MethodInfo readBounded = Require(formT.GetMethod("ReadBoundedPetXml", NpStatic), "FormCompanion.ReadBoundedPetXml(string)");
                string tempFile = Path.Combine(Path.GetTempPath(), "DesktopAICompanion-bounded-" + Guid.NewGuid().ToString("N") + ".xml");
                try
                {
                    File.WriteAllText(tempFile, "<root />", new UTF8Encoding(true));
                    Check("bounded UTF-8 BOM decode", (string)readBounded.Invoke(null, new object[] { tempFile }) == "<root />");
                }
                finally { try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { } }

                // Tile bleed on the smooth-downscale path. Scaling a sub-rectangle of a bigger bitmap makes
                // the interpolation kernel sample PAST the source rectangle, so a downscaled frame picked up
                // a column of the neighbouring tile: the reported dark line down the left edge of a pet's
                // fall frame. Only converted (alpha) pets being downscaled take that path.
                //
                // The fixture makes the bleed unmissable: tile 0 is solid black, tile 1 solid white, and
                // tile 1 is downscaled. Any dark pixel in the result came from across the boundary, because
                // nothing in tile 1 is dark.
                using (var sheet = new Bitmap(64, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(sheet))
                    {
                        g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                        g.FillRectangle(Brushes.Black, 0, 0, 32, 32);
                        g.FillRectangle(Brushes.White, 32, 0, 32, 32);
                    }
                    using (Bitmap staged = Xml.StageOneTileForDiagnostics(sheet, 2, 1, 1, 16, 16, true))
                    {
                        int darkest = 255;
                        for (int y = 0; y < staged.Height; y++)
                            for (int x = 0; x < staged.Width; x++)
                            {
                                Color c = staged.GetPixel(x, y);
                                if (c.A == 0) continue;
                                if (c.R < darkest) darkest = c.R;
                            }
                        Check("smooth downscale does not sample across the tile boundary (darkest="
                              + darkest + ")", darkest >= 250);
                    }
                }

                // Drag swing. A converted pet's drag animation carries up to 7 poses, one per horizontal
                // offset band between its body and the cursor, and the pet SWINGS from your hand. Positional
                // lag cannot drive it (the drag branch snaps the pet's centre onto the cursor every tick, so
                // lag is always zero), so it is driven by cursor VELOCITY instead. Frame 0 is the body
                // trailing furthest LEFT, so moving the cursor RIGHT must select a LOW index.
                Check("swing: still cursor hangs at the centre pose",
                    FormCompanion.DragSwingFrameIndexFor(0.0, 7) == 3);
                Check("swing: cursor moving RIGHT trails the body left (frame 0)",
                    FormCompanion.DragSwingFrameIndexFor(40.0, 7) == 0);
                Check("swing: cursor moving LEFT trails the body right (last frame)",
                    FormCompanion.DragSwingFrameIndexFor(-40.0, 7) == 6);
                Check("swing: a gentle nudge does not jump straight to the extreme",
                    FormCompanion.DragSwingFrameIndexFor(4.0, 7) > 0 &&
                    FormCompanion.DragSwingFrameIndexFor(4.0, 7) < 3);
                Check("swing: the mapping is monotonic across the range",
                    FormCompanion.DragSwingFrameIndexFor(-18.0, 7) >= FormCompanion.DragSwingFrameIndexFor(-9.0, 7) &&
                    FormCompanion.DragSwingFrameIndexFor(-9.0, 7) >= FormCompanion.DragSwingFrameIndexFor(0.0, 7) &&
                    FormCompanion.DragSwingFrameIndexFor(0.0, 7) >= FormCompanion.DragSwingFrameIndexFor(9.0, 7) &&
                    FormCompanion.DragSwingFrameIndexFor(9.0, 7) >= FormCompanion.DragSwingFrameIndexFor(18.0, 7));
                // A single-frame drag is most Android bundles, and it must not index out of range.
                Check("swing: a single-pose drag stays on frame 0",
                    FormCompanion.DragSwingFrameIndexFor(999.0, 1) == 0 &&
                    FormCompanion.DragSwingFrameIndexFor(-999.0, 1) == 0);
                Check("swing: an absurd velocity clamps instead of overflowing",
                    FormCompanion.DragSwingFrameIndexFor(100000.0, 5) == 0 &&
                    FormCompanion.DragSwingFrameIndexFor(-100000.0, 5) == 4);

                // Gaze. A converted pet's "sit and look at the mouse" animation is tagged faceCursor, and the
                // host aims it as the animation starts. The comparison is against the CHARACTER's centre, not
                // the window's, so these assertions are about the rule and the insets are tested separately.
                //
                // The sign is the whole thing and it is easy to get backwards, so it is pinned in both
                // directions rather than asserted once: unmirrored sprite art is LEFT-facing, the engine
                // mirrors for rightward, and "cursor is left of me" therefore means "do not mirror".
                Check("gaze: a cursor left of the character faces left",
                    FormCompanion.ShouldFaceLeft(100.0, 500.0));
                Check("gaze: a cursor right of the character faces right",
                    !FormCompanion.ShouldFaceLeft(900.0, 500.0));
                // Dead centre is PINNED to face-right: the rule is a strict less-than, so a cursor exactly on
                // the centre does not read as "left of me". This used to also compare the call with itself
                // under a comment about stability -- a tautology for a pure function, and a strobe would be a
                // matter of how often FaceTheCursor runs (once per animation start), not of this rule (F293).
                // The neighbourhood is asserted instead, so the boundary is where the pin says it is.
                Check("gaze: a cursor exactly on the centre faces right, and the boundary sits at the centre",
                    !FormCompanion.ShouldFaceLeft(500.0, 500.0) &&
                    FormCompanion.ShouldFaceLeft(499.999, 500.0) &&
                    !FormCompanion.ShouldFaceLeft(500.001, 500.0));
                Check("gaze: a character off the left of the screen still aims correctly",
                    !FormCompanion.ShouldFaceLeft(10.0, -120.0) && FormCompanion.ShouldFaceLeft(-300.0, -120.0));

                // Window EDGE discrimination. The host used to raise a bare WINDOW at all three window
                // borders, so a pet could not tell "I walked off the left side" from "I landed on the top".
                // It now raises WINDOW plus a discriminator, and these assertions pin both halves of the
                // bargain: the new values narrow, and the old one still catches everything.
                TNextAnimation.TOnly onLeft = TNextAnimation.TOnly.WINDOW | TNextAnimation.TOnly.WINDOW_LEFT;
                TNextAnimation.TOnly onRight = TNextAnimation.TOnly.WINDOW | TNextAnimation.TOnly.WINDOW_RIGHT;
                TNextAnimation.TOnly onTop = TNextAnimation.TOnly.WINDOW | TNextAnimation.TOnly.WINDOW_TOP;

                // The compatibility half. 955 window edges ship in the hand-authored pets and every one of
                // them says `only="window"`; if any of these three went false those pets would stop
                // transitioning at a window and simply walk off it.
                Check("window: a generic window edge still fires at all three window borders",
                    TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW, onLeft) &&
                    TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW, onRight) &&
                    TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW, onTop));
                Check("window: horizontal+ still fires at a window border",
                    TNextAnimation.Eligible(TNextAnimation.TOnly.HORIZONTAL_, onTop));

                // The discrimination half, stated as three exclusions rather than three inclusions, because
                // an implementation that simply matched everything would pass the inclusions.
                Check("window: a left-edge animation fires on the left edge only",
                    TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_LEFT, onLeft) &&
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_LEFT, onRight) &&
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_LEFT, onTop));
                Check("window: a right-edge animation fires on the right edge only",
                    TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_RIGHT, onRight) &&
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_RIGHT, onLeft) &&
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_RIGHT, onTop));
                Check("window: a top-edge animation fires on the top edge only",
                    TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_TOP, onTop) &&
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_TOP, onLeft) &&
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_TOP, onRight));

                // A window edge must not leak into a SCREEN edge, which is a different situation entirely.
                Check("window: window edges do not fire at screen borders",
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_LEFT, TNextAnimation.TOnly.VERTICAL) &&
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_TOP, TNextAnimation.TOnly.HORIZONTAL) &&
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_RIGHT, TNextAnimation.TOnly.TASKBAR));

                // NONE is "no flag given" and is taken everywhere. The three new bits all sit inside its
                // 0x7F mask, so a mistake here would silently turn every unconditional edge into a gated one.
                Check("window: an unconditional edge is still taken at every window border",
                    TNextAnimation.Eligible(TNextAnimation.TOnly.NONE, onLeft) &&
                    TNextAnimation.Eligible(TNextAnimation.TOnly.NONE, onRight) &&
                    TNextAnimation.Eligible(TNextAnimation.TOnly.NONE, onTop) &&
                    TNextAnimation.Eligible(TNextAnimation.TOnly.NONE, TNextAnimation.TOnly.NONE));

                // Vocabulary: the attribute the converter writes has to reach the flag the host matches.
                Check("window: the only= vocabulary maps to the right flags",
                    Xml.ParseOnlyFlag("window-left") == TNextAnimation.TOnly.WINDOW_LEFT &&
                    Xml.ParseOnlyFlag("window-right") == TNextAnimation.TOnly.WINDOW_RIGHT &&
                    Xml.ParseOnlyFlag("window-top") == TNextAnimation.TOnly.WINDOW_TOP &&
                    Xml.ParseOnlyFlag("window") == TNextAnimation.TOnly.WINDOW &&
                    Xml.ParseOnlyFlag("vertical") == TNextAnimation.TOnly.VERTICAL);
                // ...and the validator has to let such a pet in at all. These two lists are maintained
                // separately, and a value the parser understands but the validator refuses does not degrade:
                // it rejects the entire pet.
                Check("window: the validator accepts the window-edge vocabulary",
                    CompanionXmlValidator.IsAllowedOnly("window-left") &&
                    CompanionXmlValidator.IsAllowedOnly("window-right") &&
                    CompanionXmlValidator.IsAllowedOnly("window-top") &&
                    CompanionXmlValidator.IsAllowedOnly("window") &&
                    CompanionXmlValidator.IsAllowedOnly("vertical"));
                // The accept list is a list, not a prefix match. It first used "window-bottom" as the example
                // of something unimplemented, which Phase E then implemented -- so the example is now a
                // plausible NEAR-MISS instead, which is the shape a real mistake takes.
                Check("window: the validator still refuses a value nothing implements",
                    !CompanionXmlValidator.IsAllowedOnly("window-side") &&
                    !CompanionXmlValidator.IsAllowedOnly("window-") &&
                    !CompanionXmlValidator.IsAllowedOnly("sideways"));

                // Gripping the SIDE of a window. The opt-in rule is the whole safety story: 955 window edges
                // ship in the hand-authored pets saying only="window", and every one of them would be
                // recruited into this behaviour by a bit test rather than an exact match.
                Check("grip: only an explicit window-left/right edge takes hold",
                    FormCompanion.GripFor(TNextAnimation.TOnly.WINDOW_LEFT) == FormCompanion.WindowGrip.Left &&
                    FormCompanion.GripFor(TNextAnimation.TOnly.WINDOW_RIGHT) == FormCompanion.WindowGrip.Right);
                Check("grip: the old generic window edge does NOT take hold",
                    FormCompanion.GripFor(TNextAnimation.TOnly.WINDOW) == FormCompanion.WindowGrip.None &&
                    FormCompanion.GripFor(TNextAnimation.TOnly.WINDOW | TNextAnimation.TOnly.WINDOW_LEFT) == FormCompanion.WindowGrip.None &&
                    FormCompanion.GripFor(TNextAnimation.TOnly.NONE) == FormCompanion.WindowGrip.None &&
                    FormCompanion.GripFor(TNextAnimation.TOnly.HORIZONTAL_) == FormCompanion.WindowGrip.None);

                // Where a gripping pet sits. The insets are the character's transparent padding, and putting
                // one on the wrong side leaves the padding against the glass and the character floating a
                // hundred pixels off it -- exactly the bug the screen-edge inset work existed to fix.
                // Window 400..900, form 256 wide, 30px of padding on the left and 20 on the right.
                Check("grip: the left grip puts the character's left edge on the window's left edge",
                    FormCompanion.GripPositionX(FormCompanion.WindowGrip.Left, 400, 900, 256, 30, 20) == 370.0);
                Check("grip: the right grip puts the character's right edge on the window's right edge",
                    FormCompanion.GripPositionX(FormCompanion.WindowGrip.Right, 400, 900, 256, 30, 20) == 664.0);
                // 900 - 256 + 20 = 664, so the character's right edge (664 + 256 - 20) lands on 900.
                Check("grip: the right grip's character edge really is the window edge",
                    FormCompanion.GripPositionX(FormCompanion.WindowGrip.Right, 400, 900, 256, 30, 20) + 256 - 20 == 900.0);
                Check("grip: the left grip's character edge really is the window edge",
                    FormCompanion.GripPositionX(FormCompanion.WindowGrip.Left, 400, 900, 256, 30, 20) + 30 == 400.0);
                // A pet whose sprite fills its frame (every hand-authored pet) sits flush either way.
                Check("grip: a zero-inset pet sits flush against both sides",
                    FormCompanion.GripPositionX(FormCompanion.WindowGrip.Left, 400, 900, 256, 0, 0) == 400.0 &&
                    FormCompanion.GripPositionX(FormCompanion.WindowGrip.Right, 400, 900, 256, 0, 0) == 644.0);

                // Hanging from a window's UNDERSIDE.
                Check("hang: only an explicit window-bottom edge takes hold",
                    FormCompanion.GripFor(TNextAnimation.TOnly.WINDOW_BOTTOM) == FormCompanion.WindowGrip.Bottom &&
                    FormCompanion.GripFor(TNextAnimation.TOnly.WINDOW | TNextAnimation.TOnly.WINDOW_BOTTOM) == FormCompanion.WindowGrip.None);
                // The pet's visible TOP goes against the window's bottom edge, so its own top padding comes
                // off. Getting this backwards buries the character inside the window by twice the padding.
                Check("hang: the character's top edge lands on the window's bottom edge",
                    FormCompanion.GripPositionY(500, 40) == 460.0 &&
                    FormCompanion.GripPositionY(500, 40) + 40 == 500.0);
                Check("hang: a zero-inset pet hangs flush",
                    FormCompanion.GripPositionY(500, 0) == 500.0);

                // RIDING A DRAGGED WINDOW (N-bd-w9-host-1-01). A classic pet standing on a window moves with it by the
                // window's own delta, and by nothing else: the follow read the pet's height back from the form, whose Top
                // still held the previous step's OffsetY, so during an animation whose offset ramps each moving step
                // shifted the pet by that step's offset change and the drag ended with it sunk into (or floating over)
                // its window. Staged as a classic document's animations would be, on this process's own hidden window,
                // moved by 5 across and 10 down at each of eight steps; the real step (Timer1_Tick, NextStep, the follow)
                // does the rest. Measured for a ramping offset (0 to -20) and, as the WITNESS that nothing else moved, a
                // constant one.
                {
                    var rideFrames = new System.Collections.Generic.List<Bitmap> { new Bitmap(32, 32) };
                    var rideXml = new Xml(rideFrames, 32, 32);
                    var rideAnimations = new Animations(rideXml);
                    Func<string, int, int, int, TAnimation> sitting = delegate (string name, int id, int startOffset, int endOffset)
                    {
                        var sit = new TAnimation(name, id, rideXml);
                        for (int f = 0; f < 11; f++) sit.Sequence.Frames.Add(0);
                        sit.Start.Interval.Value = 200;
                        sit.End.Interval.Value = 200;
                        sit.Start.Opacity = 1.0;
                        sit.End.Opacity = 1.0;
                        sit.Start.UnscaledOffsetY = startOffset;
                        sit.End.UnscaledOffsetY = endOffset;
                        sit.Gravity = true;
                        return sit;
                    };
                    rideAnimations.SheepAnimations[1] = sitting("sit-and-stretch", 1, 0, -20);
                    rideAnimations.SheepAnimations[2] = sitting("sit", 2, -6, -6);
                    // HERMETIC Z-ORDER. The ride's last step is a still one, and a standing pet's still step asks
                    // CheckTopWindow whether anything covers its window's top edge. That walk runs from the top of the live
                    // desktop down to the ridden window, and this form (never shown until lane bl/d round 2) sits near the bottom of it (measured z 668
                    // of 686), where any window on the desktop can count as covering it; a z-order raise does not move it
                    // (measured, hidden and shown). So each staged pet walks a fixed list (ZOrderWalkForSelfTest): the
                    // ridden window alone, or a probe above it. A cloaked window counted there is what made both rides
                    // fault on a desktop with the Xbox app suspended (N-bd-w9-host-1-01).
                    const uint probeShowFlags = 0x0001 | 0x0002 | 0x0010 | 0x0040;  // NOSIZE | NOMOVE | NOACTIVATE | SHOWWINDOW, at HWND_TOP
                    Func<string, Form> probeForm = delegate (string title)
                    {
                        // Over the ridden window's top edge where the ride leaves it (340,480) and over the pet (x 440 to
                        // 480); a captioned tool window, so it has a title bar, no taskbar button, and Opacity 0 draws nothing.
                        return new Form { StartPosition = FormStartPosition.Manual, FormBorderStyle = FormBorderStyle.FixedToolWindow,
                            ShowInTaskbar = false, Text = title, Opacity = 0, Bounds = new Rectangle(380, 440, 200, 100) };
                    };
                    // The ridden window, SHOWN (lane bl/d round 2): a stood-on window that is hidden now drops its pet
                    // (N-bd-d-hidden-window), so a ridden window the self-test never showed would drop every rider. Borderless
                    // and Opacity 0, so it draws nothing, and shown without activation, as the probes are.
                    Func<Rectangle, Form> riddenForm = delegate (Rectangle bounds)
                    {
                        var form = new Form { StartPosition = FormStartPosition.Manual, FormBorderStyle = FormBorderStyle.None,
                            ShowInTaskbar = false, Opacity = 0, Bounds = bounds };
                        NativeMethods.SetWindowPos(form.Handle, IntPtr.Zero, 0, 0, 0, 0, probeShowFlags);
                        return form;
                    };
                    Func<IntPtr, string> probeState = delegate (IntPtr probe)
                    {
                        var title = new StringBuilder(64);
                        NativeMethods.GetWindowText(probe, title, title.Capacity);
                        return "visible=" + NativeMethods.IsWindowVisible(probe) + " cloaked=" + DesktopWindows.IsCloaked(probe) +
                            " title='" + title + "'";
                    };
                    Func<int, double, double, bool, string> rideWith = delegate (int animationId, double atX, double atY, bool cloakedAbove)
                    {
                        using (var ridden = riddenForm(new Rectangle(300, 400, 600, 300)))
                        using (var cloaker = probeForm("ride cloak probe"))
                        using (var rider = new FormCompanion(rideAnimations, rideXml))
                        {
                            string witness = "";
                            if (cloakedAbove)
                            {
                                int cloak = 1;
                                int hr = RideDwmSetWindowAttribute(cloaker.Handle, 13, ref cloak, 4);
                                NativeMethods.SetWindowPos(cloaker.Handle, IntPtr.Zero, 0, 0, 0, 0, probeShowFlags);
                                witness = " [cloak hr=" + hr + " " + probeState(cloaker.Handle) + "]";
                                rider.ZOrderWalkForSelfTest = new[] { cloaker.Handle, ridden.Handle };
                            }
                            else
                            {
                                rider.ZOrderWalkForSelfTest = new[] { ridden.Handle };
                            }
                            rider.StandOnWindowForSelfTest(ridden.Handle, animationId, atX, atY);
                            bool stepped = rider.StepForSelfTest();     // step 0 stands still: a follow needs a step behind it
                            double startX = rider.PositionXForSelfTest, startY = rider.PositionYForSelfTest;
                            for (int s = 0; s < 8; s++)
                            {
                                ridden.Location = new Point(ridden.Left + 5, ridden.Top + 10);
                                stepped &= rider.StepForSelfTest();
                            }
                            // One still step after the drag: where the pet is drawn against the window's top edge, at the
                            // offset it has now (0 = standing on it; above 0 = sunk into it).
                            stepped &= rider.StepForSelfTest();
                            int sunk = rider.Top - (ridden.Top - 32 + (int)rider.OffsetYForSelfTest);
                            // A faulted step names what the tick's catch took: under this flag nothing else records it.
                            return (stepped ? "" : "faulted (" + rider.LastTickFaultForSelfTest + ") ") +
                                (rider.PositionXForSelfTest - startX).ToString(System.Globalization.CultureInfo.InvariantCulture) + "," +
                                (rider.PositionYForSelfTest - startY).ToString(System.Globalization.CultureInfo.InvariantCulture) + " sunk " +
                                sunk.ToString(System.Globalization.CultureInfo.InvariantCulture) + witness;
                        }
                    };
                    Func<int, double, double, string> ride = delegate (int animationId, double atX, double atY)
                    {
                        return rideWith(animationId, atX, atY, false);
                    };
                    // NEGATIVE: a cloaked window over the edge is not on screen, so the pet rides on as if it were not there.
                    string cloakedRide = rideWith(2, 400, 400 - 32, true);
                    Check("ride: a CLOAKED window over the ridden window's top edge does not knock the pet off it (moved 40,80 sunk 0 " +
                          "[cloak hr=0 visible=True cloaked=True title='ride cloak probe'] expected; moved " + cloakedRide + ")",
                          cloakedRide == "40,80 sunk 0 [cloak hr=0 visible=True cloaked=True title='ride cloak probe']");
                    // POSITIVE CONTROL for the check above: a window IsWindowVisible reports and DWM does not cloak, over the
                    // same edge, still covers it (the probe is a layered window at Opacity 0, so this proves the walk's notion
                    // of visible, not what a user sees; N-bd-int-w3-06), or
                    // a walk that counted nothing at all would pass every ride check. Asked of CheckTopWindow directly, as the
                    // still step asks it: a covered pet drops through SetNewAnimation(-1) here (the staged document has no
                    // next animation), whose respawn needs the running app; the drop itself is the leg after these checks
                    // (N-bd-int-w3-03), on a document staged with a fall. "without it" is the same walk with the probe left
                    // out of the list while it is still shown above the ridden window on the live desktop, so it also proves
                    // the walk read the list.
                    // Then the SAME probe's cloak is toggled (lane bl/e, N-bd-int-w3-04): listed over the edge, cloaked it must
                    // not cover and uncloaked it must, asked of CheckTopWindow directly, so the cloak is shown to be the
                    // discriminator in a passing build and the negative ride check no longer rests on the respawn that
                    // faults under this flag. It also answers N-bd-int-w3-07: a walk that ignores the list fails here and in
                    // the positive control on answers that went FALSE for the listed probe (measured 2026-11-27), which no
                    // other window on the desktop can cause, so that case's verdict comes from the probe.
                    string coverControl, cloakToggle;
                    using (var ridden = riddenForm(new Rectangle(340, 480, 600, 300)))
                    using (var cover = probeForm("ride cover probe"))
                    using (var rider = new FormCompanion(rideAnimations, rideXml))
                    {
                        NativeMethods.SetWindowPos(cover.Handle, IntPtr.Zero, 0, 0, 0, 0, probeShowFlags);
                        rider.StandOnWindowForSelfTest(ridden.Handle, 2, 440, 480 - 32);
                        rider.ZOrderWalkForSelfTest = new[] { cover.Handle, ridden.Handle };
                        bool covered = rider.CheckTopWindowForSelfTest();
                        rider.ZOrderWalkForSelfTest = new[] { ridden.Handle };
                        bool alone = rider.CheckTopWindowForSelfTest();
                        coverControl = "covered " + covered + ", without it " + alone + " [" + probeState(cover.Handle) + "]";
                        int cloakOn = 1, cloakOff = 0;
                        int hrOn = RideDwmSetWindowAttribute(cover.Handle, 13, ref cloakOn, 4);
                        rider.ZOrderWalkForSelfTest = new[] { cover.Handle, ridden.Handle };
                        bool cloakedCovers = rider.CheckTopWindowForSelfTest();
                        int hrOff = RideDwmSetWindowAttribute(cover.Handle, 13, ref cloakOff, 4);
                        rider.ZOrderWalkForSelfTest = new[] { cover.Handle, ridden.Handle };
                        bool uncloakedCovers = rider.CheckTopWindowForSelfTest();
                        cloakToggle = "cloaked " + cloakedCovers + ", uncloaked " + uncloakedCovers + " [hr=" + hrOn + "/" + hrOff + "]";
                    }
                    Check("ride: POSITIVE CONTROL a visible, uncloaked, titled window over the ridden window's top edge covers it " +
                          "(covered True, without it False [visible=True cloaked=False title='ride cover probe'] expected; got " +
                          coverControl + ")",
                          coverControl == "covered True, without it False [visible=True cloaked=False title='ride cover probe']");
                    Check("ride: the cloak alone decides: the same probe, listed over the ridden window's top edge, covers it uncloaked " +
                          "and not cloaked (cloaked False, uncloaked True [hr=0/0] expected; got " + cloakToggle + ")",
                          cloakToggle == "cloaked False, uncloaked True [hr=0/0]");

                    // A COVER ENDS THE RIDE (N-bd-int-w3-03). The checks above ask CheckTopWindow directly, so nothing at run
                    // time watched what the still step does with a covered answer: let go of the window and take the standing
                    // animation's window gravity edge (NextStep's drop). A mutant that deleted that drop, or always took the
                    // follow path, passed every ride check. Here the real step (Timer1_Tick, NextStep) decides, on a document
                    // staged for this leg: the sit (2) has a window gravity edge to a fall (3), so the drop selects the fall
                    // and never reaches Play's respawn. Program.MyData is staged over a scratch settings file for these steps
                    // alone, because SetNewAnimation reads the taskbar option from it and it is null under this flag (the
                    // window and options self-tests stage it the same way). WITNESS: the same two steps with nothing over the
                    // edge leave the pet on the window, in its sit.
                    string dropStayed, dropCovered;
                    {
                        var dropAnimations = new Animations(rideXml);
                        TAnimation dropSit = sitting("sit", 2, -6, -6);
                        dropSit.EndGravity.Add(new TNextAnimation(3, 1, TNextAnimation.TOnly.WINDOW));
                        dropAnimations.SheepAnimations[2] = dropSit;
                        dropAnimations.SheepAnimations[3] = sitting("fall", 3, -6, -6);
                        Func<bool, string> standThenStep = delegate (bool covered)
                        {
                            using (var ridden = riddenForm(new Rectangle(340, 480, 600, 300)))
                            using (var cover = covered ? probeForm("ride drop probe") : null)
                            using (var rider = new FormCompanion(dropAnimations, rideXml))
                            {
                                rider.ZOrderWalkForSelfTest = new[] { ridden.Handle };
                                rider.StandOnWindowForSelfTest(ridden.Handle, 2, 440, 480 - 32);
                                bool stepped = rider.StepForSelfTest();     // step 0 asks nothing: a still step needs one behind it
                                if (cover != null)
                                {
                                    NativeMethods.SetWindowPos(cover.Handle, IntPtr.Zero, 0, 0, 0, 0, probeShowFlags);
                                    rider.ZOrderWalkForSelfTest = new[] { cover.Handle, ridden.Handle };
                                }
                                stepped &= rider.StepForSelfTest();
                                IntPtr stoodOn = rider.WindowForSelfTest;
                                return (stepped ? "" : "faulted (" + rider.LastTickFaultForSelfTest + ") ") +
                                    (stoodOn == ridden.Handle ? "on the window" : stoodOn == IntPtr.Zero ? "off any window" : "on another window") +
                                    ", animation " + rider.AnimationIdForSelfTest.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            }
                        };
                        LocalData dataBefore = Program.MyData;
                        string dropSettings = Path.Combine(Path.GetTempPath(), "dp-ridedrop-selftest-" + Guid.NewGuid().ToString("N") + ".json");
                        try
                        {
                            Program.MyData = new LocalData(new AppSettingsStore(dropSettings, new string[0]));
                            dropStayed = standThenStep(false);
                            dropCovered = standThenStep(true);
                        }
                        finally
                        {
                            Program.MyData = dataBefore;
                            DeleteSettingsProbe(dropSettings);
                        }
                    }
                    Check("ride: WITNESS with nothing over the ridden window's top edge, the same two steps leave the pet standing on " +
                          "it in its sit (on the window, animation 2 expected; got " + dropStayed + ")",
                          dropStayed == "on the window, animation 2");
                    Check("ride: a window over the ridden window's top edge ends the ride: the real step lets go of the window and " +
                          "takes the sit's window gravity edge to the fall (off any window, animation 3 expected; got " + dropCovered + ")",
                          dropCovered == "off any window, animation 3");

                    string ramped = ride(1, 400, 400 - 32), steady = ride(2, 400, 400 - 32);
                    Check("ride: a pet whose offset ramps moves with a dragged window by the window's delta alone and still stands " +
                          "on it (moved 40,80 sunk 0 expected; moved " + ramped + ")", ramped == "40,80 sunk 0");
                    Check("ride: WITNESS a pet whose offset holds moves with the window by its delta and still stands on it " +
                          "(moved 40,80 sunk 0 expected; moved " + steady + ")", steady == "40,80 sunk 0");
                    // Not a check: what the follow does with a sub-pixel position, which the old read-back truncated away.
                    sb.AppendLine("NOTE: ride: from a sub-pixel start (400.5, 367.5) a held offset moved " + ride(2, 400.5, 367.5));

                    // LANDING ON, AND HANGING FROM, A CLOAKED WINDOW (N-bd-int-w3-02). FallDetect and RiseDetect take their
                    // candidates from EnumWindows through their own filters, which kept a cloaked window (IsWindowVisible is
                    // true for it, though it is not on screen), so a falling pet could land on, and a rising pet hang from, a
                    // surface nobody can see; CheckTopWindow no longer counts a cloaked window above a candidate, so those
                    // filters are the only guard. One shown, titled probe is offered alone through the staged pet's candidate
                    // list (EnumWindowsForSelfTest) and z-order walk, cloaked for the NEGATIVE checks and with the cloak lifted
                    // for their POSITIVE CONTROLS, so the cloak is the only thing that differs. The probe sits on the staged
                    // pet's work area (its constructor picks the primary screen) and the pet is placed from its own form size,
                    // so the verdicts do not depend on the desktop. Neither detector reaches the respawn that needs the app.
                    string fallCloaked, riseCloaked, fallShown, riseShown, fallUnlisted, riseUnlisted;
                    using (var rider = new FormCompanion(rideAnimations, rideXml))
                    {
                        Rectangle area = Screen.PrimaryScreen.WorkingArea;
                        int petWidth = rider.Width, petHeight = rider.Height;
                        // Low enough for FallDetect's 20 px clearance above the falling pet, wide enough for its half-width
                        // rule and for RiseDetect's whole-width rule, and its bottom well above the work area's.
                        var probeBounds = new Rectangle(area.X + 100, area.Y + petHeight + 60, petWidth + 200, 100);
                        using (var probe = new Form { StartPosition = FormStartPosition.Manual, FormBorderStyle = FormBorderStyle.FixedToolWindow,
                                   ShowInTaskbar = false, Text = "surface probe", Opacity = 0, Bounds = probeBounds })
                        {
                            int cloak = 1;
                            string hr = "cloak hr=" + RideDwmSetWindowAttribute(probe.Handle, 13, ref cloak, 4);
                            NativeMethods.SetWindowPos(probe.Handle, IntPtr.Zero, 0, 0, 0, 0, probeShowFlags);
                            NativeMethods.RECT edge;
                            FormCompanion.SurfaceRect(probe.Handle, out edge);   // the detectors' own measure (N-audit-1106-228)
                            rider.EnumWindowsForSelfTest = new[] { probe.Handle };
                            rider.ZOrderWalkForSelfTest = new[] { probe.Handle };   // FallDetect's cover test walks it
                            Func<string> land = delegate
                            {
                                // A step of 10 from 4 px above the probe's top, over its left part.
                                IntPtr chosen;
                                int top;
                                bool found = rider.FallDetectForSelfTest(edge.Left + 20, edge.Top - petHeight - 4, 10, out chosen, out top);
                                return (!found ? "none" : chosen == probe.Handle && top == edge.Top ? "the probe's top"
                                    : "another window (top " + top + ")") + " [" + hr + " " + probeState(probe.Handle) + "]";
                            };
                            Func<string> hang = delegate
                            {
                                // A step of -10 from 4 px below the probe's bottom, under its left part.
                                IntPtr chosen;
                                int bottom;
                                bool found = rider.RiseDetectForSelfTest(edge.Left + 20, edge.Bottom + 4, -10, out chosen, out bottom);
                                return (!found ? "none" : chosen == probe.Handle && bottom == edge.Bottom ? "the probe's bottom"
                                    : "another window (bottom " + bottom + ")") + " [" + hr + " " + probeState(probe.Handle) + "]";
                            };
                            fallCloaked = land();
                            riseCloaked = hang();
                            cloak = 0;
                            hr = "uncloak hr=" + RideDwmSetWindowAttribute(probe.Handle, 13, ref cloak, 4);
                            fallShown = land();
                            riseShown = hang();
                            // WITHOUT IT (lane bl/e, N-bd-int-w3-11): the same shown, uncloaked probe left out of the candidate
                            // list. Both detectors must then find nothing, so the land and hang verdicts above are shown to
                            // come from the staged list: a detector that ignored it and enumerated the live desktop would find
                            // this probe, a real top-level window, and the ride walk's seam already had this leg.
                            rider.EnumWindowsForSelfTest = new IntPtr[0];
                            fallUnlisted = land();
                            riseUnlisted = hang();
                        }
                    }
                    Check("land: a falling pet does not land on a CLOAKED window across its path (none [cloak hr=0 visible=True " +
                          "cloaked=True title='surface probe'] expected; got " + fallCloaked + ")",
                          fallCloaked == "none [cloak hr=0 visible=True cloaked=True title='surface probe']");
                    Check("land: POSITIVE CONTROL a falling pet lands on the same window once its cloak is lifted (the probe's top " +
                          "[uncloak hr=0 visible=True cloaked=False title='surface probe'] expected; got " + fallShown + ")",
                          fallShown == "the probe's top [uncloak hr=0 visible=True cloaked=False title='surface probe']");
                    Check("hang: a rising pet does not hang from a CLOAKED window over its head (none [cloak hr=0 visible=True " +
                          "cloaked=True title='surface probe'] expected; got " + riseCloaked + ")",
                          riseCloaked == "none [cloak hr=0 visible=True cloaked=True title='surface probe']");
                    Check("hang: POSITIVE CONTROL a rising pet hangs from the same window once its cloak is lifted (the probe's " +
                          "bottom [uncloak hr=0 visible=True cloaked=False title='surface probe'] expected; got " + riseShown + ")",
                          riseShown == "the probe's bottom [uncloak hr=0 visible=True cloaked=False title='surface probe']");
                    Check("land: the candidates come from the staged list: with the shown probe left out of it, a falling pet finds " +
                          "nothing (none [uncloak hr=0 visible=True cloaked=False title='surface probe'] expected; got " + fallUnlisted + ")",
                          fallUnlisted == "none [uncloak hr=0 visible=True cloaked=False title='surface probe']");
                    Check("hang: the candidates come from the staged list: with the shown probe left out of it, a rising pet finds " +
                          "nothing (none [uncloak hr=0 visible=True cloaked=False title='surface probe'] expected; got " + riseUnlisted + ")",
                          riseUnlisted == "none [uncloak hr=0 visible=True cloaked=False title='surface probe']");

                    // ---- lane bl/d ----
                    // A STOOD-ON OR GRIPPED WINDOW THAT BECOMES CLOAKED (N-bd-int-w3-13). Once a pet had taken a window, nothing
                    // asked whether that window itself had been cloaked (a suspended UWP app, a move to another virtual desktop):
                    // its rect does not change and it stays IsWindowVisible. Each leg cloaks the window the pet holds and then
                    // lifts the cloak, so the cloak is the only thing that differs between the two answers.
                    string standCloaked;
                    using (var ridden = riddenForm(new Rectangle(340, 480, 600, 300)))
                    using (var rider = new FormCompanion(rideAnimations, rideXml))
                    {
                        rider.StandOnWindowForSelfTest(ridden.Handle, 2, 440, 480 - 32);
                        rider.ZOrderWalkForSelfTest = new[] { ridden.Handle };
                        int cloak = 1;
                        int hr = RideDwmSetWindowAttribute(ridden.Handle, 13, ref cloak, 4);
                        bool leavesCloaked = rider.CheckTopWindowForSelfTest();
                        cloak = 0;
                        int uhr = RideDwmSetWindowAttribute(ridden.Handle, 13, ref cloak, 4);
                        bool leavesShown = rider.CheckTopWindowForSelfTest();
                        standCloaked = "cloaked " + leavesCloaked + ", uncloaked " + leavesShown + " [hr=" + hr + "/" + uhr + "]";
                    }
                    Check("stand: a pet standing on a window that becomes CLOAKED leaves it, and stays once the cloak is lifted " +
                          "(cloaked True, uncloaked False [hr=0/0] expected; got " + standCloaked + ")",
                          standCloaked == "cloaked True, uncloaked False [hr=0/0]");
                    // ---- lane bl/d round 2 ---- N-bd-d-hidden-window: a stood-on window that becomes HIDDEN (not closed,
                    // not cloaked) drops the pet too, and showing it again keeps it, so the hide is the only difference.
                    string standHidden;
                    using (var ridden = riddenForm(new Rectangle(340, 480, 600, 300)))
                    using (var rider = new FormCompanion(rideAnimations, rideXml))
                    {
                        rider.StandOnWindowForSelfTest(ridden.Handle, 2, 440, 480 - 32);
                        rider.ZOrderWalkForSelfTest = new[] { ridden.Handle };
                        NativeMethods.ShowWindow(ridden.Handle, 0);            // SW_HIDE
                        bool leavesHidden = rider.CheckTopWindowForSelfTest();
                        NativeMethods.ShowWindow(ridden.Handle, 4);            // SW_SHOWNOACTIVATE
                        bool leavesShown = rider.CheckTopWindowForSelfTest();
                        standHidden = "hidden " + leavesHidden + ", shown again " + leavesShown;
                    }
                    Check("stand: a pet standing on a window that becomes HIDDEN leaves it, and stays once it is shown again " +
                          "(hidden True, shown again False expected; got " + standHidden + ")",
                          standHidden == "hidden True, shown again False");
                    string gripCloaked;
                    using (var gripProbe = probeForm("grip cloak probe"))
                    {
                        NativeMethods.SetWindowPos(gripProbe.Handle, IntPtr.Zero, 0, 0, 0, 0, probeShowFlags);
                        NativeMethods.RECT unused;
                        int cloak = 1;
                        int hr = RideDwmSetWindowAttribute(gripProbe.Handle, 13, ref cloak, 4);
                        bool lostCloaked = FormCompanion.GripWindowLost(gripProbe.Handle, out unused);
                        cloak = 0;
                        int uhr = RideDwmSetWindowAttribute(gripProbe.Handle, 13, ref cloak, 4);
                        bool lostShown = FormCompanion.GripWindowLost(gripProbe.Handle, out unused);
                        gripCloaked = "cloaked " + lostCloaked + ", uncloaked " + lostShown + " [hr=" + hr + "/" + uhr + " " + probeState(gripProbe.Handle) + "]";
                    }
                    Check("grip: a gripped window that becomes CLOAKED is let go, and held once the cloak is lifted (cloaked True, " +
                          "uncloaked False [hr=0/0 visible=True cloaked=False title='grip cloak probe'] expected; got " + gripCloaked + ")",
                          gripCloaked == "cloaked True, uncloaked False [hr=0/0 visible=True cloaked=False title='grip cloak probe']");

                    // THE COVER TEST READS THE CHARACTER'S SPAN (N-audit-1106-230). CheckTopWindow tested eSheep's fixed 40 px
                    // from the frame's left edge, so for a padded frame it tested padding. Staged: a 200 px frame whose character
                    // is drawn at x 150 to 190 only, stood at x 440 on a window whose top is at 480, so the character spans 590
                    // to 630. One probe covers the old strip (x 380 to 580) and none of the character; the other covers the
                    // character (x 560 to 660) and none of the strip. One still step first, so the pet shows its frame.
                    string coverSpan;
                    using (var padded = new Bitmap(200, 32))
                    {
                        using (Graphics g = Graphics.FromImage(padded)) { g.Clear(Color.Magenta); g.FillRectangle(Brushes.Red, 150, 0, 40, 32); }   // padding in the colour key, as a classic sheet draws it
                        var paddedXml = new Xml(new System.Collections.Generic.List<Bitmap> { padded }, 200, 32);
                        var paddedAnimations = new Animations(paddedXml);
                        var still = new TAnimation("sit", 2, paddedXml);
                        for (int f = 0; f < 11; f++) still.Sequence.Frames.Add(0);
                        still.Start.Interval.Value = 200;
                        still.End.Interval.Value = 200;
                        still.Start.Opacity = 1.0;
                        still.End.Opacity = 1.0;
                        still.Gravity = true;
                        paddedAnimations.SheepAnimations[2] = still;
                        using (var ridden = riddenForm(new Rectangle(340, 480, 600, 300)))
                        using (var stripProbe = new Form { StartPosition = FormStartPosition.Manual, FormBorderStyle = FormBorderStyle.FixedToolWindow,
                                   ShowInTaskbar = false, Text = "strip probe", Opacity = 0, Bounds = new Rectangle(380, 440, 200, 100) })
                        using (var characterProbe = new Form { StartPosition = FormStartPosition.Manual, FormBorderStyle = FormBorderStyle.FixedToolWindow,
                                   ShowInTaskbar = false, Text = "character probe", Opacity = 0, Bounds = new Rectangle(560, 440, 100, 100) })
                        using (var rider = new FormCompanion(paddedAnimations, paddedXml))
                        {
                            NativeMethods.SetWindowPos(stripProbe.Handle, IntPtr.Zero, 0, 0, 0, 0, probeShowFlags);
                            NativeMethods.SetWindowPos(characterProbe.Handle, IntPtr.Zero, 0, 0, 0, 0, probeShowFlags);
                            // Sized to its 200 px cell as Show(w, h) sizes a shown pet (SizeToCell); a staged pet is never shown.
                            rider.OpenHiddenForTick(200, 32);
                            rider.StandOnWindowForSelfTest(ridden.Handle, 2, 440, 480 - 32);
                            rider.ZOrderWalkForSelfTest = new[] { ridden.Handle };
                            bool stepped = rider.StepForSelfTest();
                            rider.ZOrderWalkForSelfTest = new[] { stripProbe.Handle, ridden.Handle };
                            bool stripCovers = rider.CheckTopWindowForSelfTest();
                            rider.ZOrderWalkForSelfTest = new[] { characterProbe.Handle, ridden.Handle };
                            bool characterCovers = rider.CheckTopWindowForSelfTest();
                            coverSpan = (stepped ? "" : "faulted (" + rider.LastTickFaultForSelfTest + ") ") +
                                "strip " + stripCovers + ", character " + characterCovers + " [span " + rider.CharacterSpanForSelfTest + "]";
                        }
                    }
                    Check("cover: a window over a padded pet's CHARACTER covers its surface and one over only the old 40 px strip " +
                          "of padding does not (strip False, character True [span 590..630] expected; got " + coverSpan + ")",
                          coverSpan == "strip False, character True [span 590..630]");

                    // A CLASSIC PET MEASURES A WINDOW BY ITS VISIBLE FRAME (N-audit-1106-228, owner decision (a)). GetWindowRect
                    // includes the invisible resize border of a sizable window, so a classic pet hung below a window's visible
                    // underside and clung outside its sides. A sizable probe, offered alone: the hang's bottom and a grip's
                    // sides are compared with DWM's frame read here directly, and the WITNESS is that GetWindowRect really is
                    // wider on this desktop, or the comparison could not tell the two measures apart.
                    string frameRead, frameWant, frameWitness;
                    using (var rider = new FormCompanion(rideAnimations, rideXml))
                    {
                        Rectangle area = Screen.PrimaryScreen.WorkingArea;
                        int petWidth = rider.Width, petHeight = rider.Height;
                        var sizableBounds = new Rectangle(area.X + 100, area.Y + petHeight + 60, petWidth + 200, 140);
                        using (var sizable = new Form { StartPosition = FormStartPosition.Manual, FormBorderStyle = FormBorderStyle.Sizable,
                                   ShowInTaskbar = false, Text = "frame probe", Opacity = 0, Bounds = sizableBounds })
                        {
                            NativeMethods.SetWindowPos(sizable.Handle, IntPtr.Zero, 0, 0, 0, 0, probeShowFlags);
                            Rectangle visible = DesktopWindows.VisualBounds(sizable.Handle);
                            NativeMethods.RECT raw;
                            NativeMethods.GetWindowRect(new System.Runtime.InteropServices.HandleRef(sizable, sizable.Handle), out raw);
                            rider.EnumWindowsForSelfTest = new[] { sizable.Handle };
                            rider.ZOrderWalkForSelfTest = new[] { sizable.Handle };
                            IntPtr chosen;
                            int bottom;
                            bool hung = rider.RiseDetectForSelfTest(visible.Left + 20, visible.Bottom + 4, -10, out chosen, out bottom);
                            NativeMethods.RECT grip;
                            bool lost = FormCompanion.GripWindowLost(sizable.Handle, out grip);
                            frameRead = "hang " + (hung ? bottom.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none") +
                                ", grip " + (lost ? "lost" : grip.Left + ".." + grip.Right);
                            frameWant = "hang " + visible.Bottom + ", grip " + visible.Left + ".." + visible.Right;
                            frameWitness = "border " + (raw.Bottom - visible.Bottom) + "/" + (visible.Left - raw.Left) + "/" + (raw.Right - visible.Right);
                        }
                    }
                    Check("frame: a classic pet hangs from a sizable window's VISIBLE underside and grips its visible sides, not " +
                          "GetWindowRect's invisible border (" + frameWant + " expected, " + frameWitness + "; got " + frameRead + ")",
                          frameRead == frameWant && frameWitness != "border 0/0/0" && !frameWitness.Contains("-"));

                    // THE BRING-TO-FRONT OPTION HAS ONE PREDICATE (N-bd-int-w3-12). FallDetect raises the window a pet landed on
                    // when the user's option is on, and never for a staged pet; the term that excludes the staged pet was
                    // guarded by nothing. The option is counted, so the staged leg also proves it is not read there.
                    int optionReads = 0;
                    Func<bool> optionOn = delegate { optionReads++; return true; };
                    Func<bool> optionOff = delegate { optionReads++; return false; };
                    bool raisesLive = FormCompanion.RaisesLandedWindow(false, optionOn);
                    bool raisesOff = FormCompanion.RaisesLandedWindow(false, optionOff);
                    int readsBeforeStaged = optionReads;
                    bool raisesStaged = FormCompanion.RaisesLandedWindow(true, optionOn);
                    string raise = "live " + raisesLive + ", option off " + raisesOff + ", staged " + raisesStaged +
                                   " (reads " + (optionReads - readsBeforeStaged) + ")";
                    Check("raise: the landed-on window is brought forward when the option is on and the pet is not staged, and " +
                          "never when staged, which does not read the option (live True, option off False, staged False (reads 0) " +
                          "expected; got " + raise + ")",
                          raise == "live True, option off False, staged False (reads 0)");
                }

                // ---- VELOCITY SCALING ----
                // Velocity is never scaled DOWN and is still scaled UP. The screen does not shrink with the
                // pet, so multiplying velocity by a sub-1 size factor made a small companion lethargic rather
                // than small: measured at 25% against a 1080px screen, `fall` fell from 250 px/s to 50 (4.3s
                // to cross -> 21.6s) and `climb` from 60 to 20 (18s -> 54s), while body-lengths per second
                // stayed put (fall 1.16 -> 0.93), which is what proves the world got bigger rather than the
                // pet getting slower.
                Check("scale: below 1:1 a velocity is untouched, so a small pet is small and not slow",
                    ScalePolicy.ScaleVelocity(10, 0.25) == 10 &&
                    ScalePolicy.ScaleVelocity(2, 0.25) == 2 &&
                    ScalePolicy.ScaleVelocity(-6, 0.5) == -6);
                // ABOVE 1:1 it still scales, or a 400% pet's jump rises the emitter's fixed 48px on an 860px
                // body -- 6% of its own height, a twitch rather than a leap.
                Check("scale: above 1:1 a velocity still scales, so a big pet is not mincing",
                    ScalePolicy.ScaleVelocity(10, 2.0) == ScalePolicy.ScaleD(10, 2.0) &&
                    ScalePolicy.ScaleVelocity(10, 2.0) == 20 &&
                    ScalePolicy.ScaleVelocity(-15, 4.0) == -60);
                Check("scale: 1:1 is the hinge and changes nothing",
                    ScalePolicy.ScaleVelocity(7, 1.0) == 7 && ScalePolicy.ScaleVelocity(-7, 1.0) == -7);
                // THE ORIGINAL BUG IS NOW UNREACHABLE RATHER THAN FLOORED. A walk of 2 at 25% used to be 0.5,
                // which banker's rounding takes to exactly 0, and the pet played its walk cycle on the spot
                // for ever (reported on a 25% Luffy). ScaleD still does that; ScaleVelocity no longer asks it
                // to. Asserted as the PAIR, because the first line alone would pass if the floor came back and
                // the second alone would pass if the whole policy were reverted.
                Check("scale: the freeze is unreachable, not floored",
                    ScalePolicy.ScaleD(2, 0.25) == 0 && ScalePolicy.ScaleVelocity(2, 0.25) == 2);
                Check("scale: no non-zero velocity reaches zero at any scale",
                    ScalePolicy.ScaleVelocity(1, 0.25) != 0 &&
                    ScalePolicy.ScaleVelocity(-1, 0.25) != 0 &&
                    ScalePolicy.ScaleVelocity(1, 1.0) != 0 &&
                    ScalePolicy.ScaleVelocity(1, 4.0) != 0);
                Check("scale: direction is preserved at every scale",
                    ScalePolicy.ScaleVelocity(-2, 0.25) < 0 && ScalePolicy.ScaleVelocity(2, 0.25) > 0 &&
                    ScalePolicy.ScaleVelocity(-2, 4.0) < 0 && ScalePolicy.ScaleVelocity(2, 4.0) > 0);
                // ...but a STILL pose must not be given motion it never had.
                Check("scale: zero stays zero at every scale",
                    ScalePolicy.ScaleVelocity(0, 0.25) == 0 &&
                    ScalePolicy.ScaleVelocity(0, 4.0) == 0 &&
                    ScalePolicy.ScaleVelocity(0, 1.0) == 0);
                // A POSITION is not a velocity and must still shrink, or a scaled pet's offsets detach from
                // its sprite. Animations.UpdateValues uses ScaleD for OffsetY and ScaleVelocity for X/Y, and
                // this is what stops a future edit "simplifying" them into one call.
                Check("scale: an OFFSET still scales down, unlike a velocity",
                    ScalePolicy.ScaleD(40, 0.25) == 10 && ScalePolicy.ScaleVelocity(40, 0.25) == 40);

                // ---- THE GLOBAL SIZE PERCENT MUST SURVIVE A SAVE ----
                // ScalePercent is the one persisted field absent from BOTH AppSettingsStore.Clone and
                // MergeChangedFields. Diffed programmatically against all 50 members of the settings
                // document: every other one appears in both, and the nine that do not are `const`.
                // The comment above MergeChangedFields documents exactly this failure mode -- "a field not
                // listed is silently dropped and Save still returns true".
                //
                // It survives a NORMAL save by luck: that path keeps the document read from disk, which
                // still carries the value. The loss is the recovery path, where TryRead does not return
                // Loaded (settings.json missing or corrupt) and SaveMerged falls back to Clone(settings),
                // which drops the field. Save returns true and every pet without a per-pet override
                // silently reverts to 100%.
                string scaleProbePath = Path.Combine(
                    Path.GetTempPath(), "dp-scaleprobe-selftest-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    File.WriteAllText(scaleProbePath,
                        "{\"schemaVersion\":2,\"scalePercent\":150}", new UTF8Encoding(false));
                    var scaleStore = new AppSettingsStore(scaleProbePath, new string[0]);
                    var sd = new LocalData(scaleStore);
                    Check("scale percent: a hand-set global percent is read back",
                        sd.GetEffectivePetScalePercent("nosuchpet") == 150);

                    // The recovery path: the file is gone when the next save runs, so SaveMerged cannot
                    // merge onto it and clones the in-memory document instead.
                    File.Delete(scaleProbePath);
                    sd.SetPetMonitor("probe", 0);        // any write, to drive a save

                    var reopened = new AppSettingsStore(scaleProbePath, new string[0]);
                    var sd2 = new LocalData(reopened);
                    Check("scale percent: it survives a save that could not read the old file",
                        sd2.GetEffectivePetScalePercent("nosuchpet") == 150);

                    // WITNESS for the tidy-up assertion below: the store really does write a .bak (the first
                    // Load normalises AutoStartPets 0 -> 1 and saves over the existing file) and a .lock
                    // lease beside the probe, so "all three are gone" afterwards is a claim that can fail.
                    Check("WITNESS scale percent: the store wrote a .bak and a .lock beside the probe",
                        File.Exists(scaleProbePath + ".bak") && File.Exists(scaleProbePath + ".lock"));
                }
                finally { DeleteSettingsProbe(scaleProbePath); }
                // This finally deleted only the .json until 2026-09-29, while the pin probe below cleaned all
                // three: 304 orphaned .bak/.lock files had accumulated in %TEMP% in five days (F294).
                Check("scale percent: the probe's .json, .bak and .lock are all removed afterwards",
                    !File.Exists(scaleProbePath) && !File.Exists(scaleProbePath + ".bak") &&
                    !File.Exists(scaleProbePath + ".lock"));

                // ---- PER-PET MONITOR PIN ----
                // Pinning is stored per pet TYPE and validated against the CURRENT screen list on every read.
                // A pin to an unplugged display must read as UNPINNED, or the pet would be hidden for ever on
                // a monitor that no longer exists -- a setting that makes a pet disappear permanently is worse
                // than one that is ignored.
                string pinProbePath = Path.Combine(
                    Path.GetTempPath(), "dp-pinprobe-selftest-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    var store = new AppSettingsStore(pinProbePath, new string[0]);
                    var d = new LocalData(store);

                    Check("pin: a pet is unpinned by default", d.GetPetMonitor("hornet", 2) == -1);
                    d.SetPetMonitor("hornet", 1);
                    Check("pin: a pinned pet reports its screen", d.GetPetMonitor("hornet", 2) == 1);
                    Check("pin: the pin is per TYPE, not global", d.GetPetMonitor("pearl", 2) == -1);
                    // The unplugged-monitor case, which is the whole reason this is validated at READ time.
                    Check("pin: a pin to a screen that is gone reads as unpinned",
                        d.GetPetMonitor("hornet", 1) == -1);
                    Check("pin: ...and returns when the screen comes back",
                        d.GetPetMonitor("hornet", 2) == 1);
                    d.SetPetMonitor("hornet", -1);
                    Check("pin: a negative display unpins", d.GetPetMonitor("hornet", 2) == -1);
                    Check("pin: an empty id is refused rather than stored", !d.SetPetMonitor("", 0));
                    // Re-pinning must REPLACE, not accumulate a second row for the same pet.
                    d.SetPetMonitor("hornet", 0);
                    d.SetPetMonitor("hornet", 1);
                    Check("pin: re-pinning replaces rather than duplicating", d.GetPetMonitor("hornet", 2) == 1);
                }
                finally
                {
                    // The store writes a .bak and a .lock beside the file, so all three have to go. Without
                    // this the gate left 3 files in %TEMP% on EVERY run: 118 runs had accumulated 354 files
                    // before anyone looked. Shared with the scale probe above, which had re-grown the same
                    // leak on its own by deleting only the .json.
                    DeleteSettingsProbe(pinProbePath);
                }
                // Asserted, as the scale probe's is (R-055): this probe's tidy-up was the one of the two the
                // file never checked, so a regression that re-grew the .bak/.lock leak here had no gate.
                Check("pin: the probe's .json, .bak and .lock are all removed afterwards",
                    !File.Exists(pinProbePath) && !File.Exists(pinProbePath + ".bak") && !File.Exists(pinProbePath + ".lock"));

                // ---- PET DISPLAY NAMES ----
                // ---- CONVERTED vs HAND-AUTHORED PROVENANCE ----
                // Decides how About labels the header's <version>: a hand-authored pet's is the author's own
                // (the shipped sheep range over 0.1, 0.3, 1.2.3 and 8.0), a converted one's is the
                // converter's output-format number. A source invariant pins the label to this predicate, so
                // this is the half that proves the predicate answers correctly -- using the real author
                // strings the shipped corpus actually carries, not invented ones.
                Check("provenance: the converter's own author string reads as converted",
                    CompanionCatalog.IsConvertedAuthor(CompanionCatalog.ConvertedAuthor));
                Check("provenance: a shipped hand-authored pet does NOT",
                    !CompanionCatalog.IsConvertedAuthor("Adriano") &&
                    !CompanionCatalog.IsConvertedAuthor("Michelle!"));
                Check("provenance: a missing or blank author is not converted",
                    !CompanionCatalog.IsConvertedAuthor(null) &&
                    !CompanionCatalog.IsConvertedAuthor("") &&
                    !CompanionCatalog.IsConvertedAuthor("   "));
                // Tolerant at READ time on purpose: a hand-edited or re-serialised header can pick up
                // padding or a case change, and mislabelling one row is a better outcome than a crash or a
                // silent false. The GATE compares the two source literals case-sensitively; this does not.
                Check("provenance: padding and casing in the header are tolerated",
                    CompanionCatalog.IsConvertedAuthor("  Converted from a Shimeji skin  ") &&
                    CompanionCatalog.IsConvertedAuthor("converted from a shimeji SKIN"));
                // A near-miss must NOT match, or every pet mentioning a conversion in its author line
                // would lose its real version label.
                Check("provenance: a merely similar author string does not match",
                    !CompanionCatalog.IsConvertedAuthor("Converted from a Shimeji skin by hand") &&
                    !CompanionCatalog.IsConvertedAuthor("Shimeji skin"));

                // A pet id must never reach the user. The tray holds only ids, so it resolves them through
                // DisplayNameForId; the trap is that the generic fallback TITLE-CASES a folder id, which
                // turns the built-in into "ESheep" and a converted skin into "Shimeji 3x56f4pl".
                Check("name: the built-in keeps its own casing rather than being title-cased",
                    CompanionCatalog.DisplayNameForId(CompanionCatalog.BuiltInPetId) == CompanionCatalog.BuiltInPetId);
                // A FIXED absent id, deliberately: the built-in returns before the cache is consulted, so
                // asserting against it proves nothing about caching, and a random id never hits the cache
                // twice. This one is not installed, so it falls to the prettifier, whose answer differs from
                // the id -- which is what makes a cache that stored the id instead of the name detectable.
                const string absent = "dp_selftest_absent_pet";
                string firstLook = CompanionCatalog.DisplayNameForId(absent);
                string secondLook = CompanionCatalog.DisplayNameForId(absent);
                Check("name: an id that is not installed still answers rather than throwing",
                    !string.IsNullOrEmpty(firstLook));
                Check("name: the cache returns the NAME on a repeat lookup, not the id",
                    secondLook == firstLook && secondLook == CompanionCatalog.PrettyName(absent) &&
                    secondLook != absent);
                // PrettyName is the fallback the tray must NOT be using for a pet with a header.
                Check("name: the prettifier is what would have produced the bad label",
                    CompanionCatalog.PrettyName("eSheep") == "ESheep");
                // The two DisplayName branches, so the distinction the whole fix rests on is shown to be
                // real: supplying the header name keeps it, and supplying null LOSES it to the folder id.
                // This is the runtime half; the source invariant in tests\runtime-hardening-selftest.ps1
                // asserts DisplayNameForId actually passes ReadHeaderNameForId rather than null, because a
                // build output carries no bundled pets and any assertion over INSTALLED pets would pass
                // vacuously on a clean runner -- which is how a resolver nobody wires up survives.
                Check("name: a supplied header name wins over the folder id",
                    CompanionCatalog.DisplayName("shimeji-abc123", "Monkey D. Luffy") == "Monkey D. Luffy");
                Check("name: ...and supplying null is exactly what loses it",
                    CompanionCatalog.DisplayName("shimeji-abc123", null) == "Shimeji Abc123");

                // Forget reaches every per-id cache through one call (F249, F336): the pane's stats and icon
                // caches subscribe to Forgotten, so a writer that calls Forget invalidates all three. A
                // writer that forgot to call it is what the source invariants pin; this pins the raise.
                string forgotten = null;
                int raises = 0;
                Action<string> listener = delegate(string id) { forgotten = id; raises++; };
                CompanionCatalog.Forgotten += listener;
                try
                {
                    CompanionCatalog.Forget("dp_selftest_rewritten_pet");
                    Check("name: Forget raises Forgotten with the id, so the pane's caches follow",
                        forgotten == "dp_selftest_rewritten_pet" && raises == 1);
                    forgotten = null;
                    CompanionCatalog.Forget(null);
                    // COUNTED, not compared (RA-257): the listener can only store the null being tested, so
                    // `forgotten == null` passed whether or not Forget(null) raised.
                    Check("name: WITNESS Forget of nothing raises nothing", raises == 1);
                }
                finally { CompanionCatalog.Forgotten -= listener; }

                // The header read runs to </header> (F250) and is cached per file (F251). The old fixed 32K
                // read missed a petname behind a long <info> or a large icon; the old uncached read reopened
                // every installed pet's file on every tray open.
                string headerDir = Path.Combine(Path.GetTempPath(), "dp-headerprobe-selftest-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(headerDir);
                    string headerXml = Path.Combine(headerDir, "animations.xml");
                    string longInfo = new string('a', 40 * 1024);   // past the old 32K read, inside the new bound
                    File.WriteAllText(headerXml,
                        "<?xml version=\"1.0\"?><animations><header><author>x</author><title>t</title><info>" +
                        longInfo + "</info><petname>Deep Name</petname></header><image></image></animations>");
                    int readsBefore = CompanionCatalog.HeaderFileReads;
                    Check("header: a petname past the old 32K read is still found",
                        CompanionCatalog.ReadHeaderName(headerXml) == "Deep Name");
                    Check("header: WITNESS the first look read the file", CompanionCatalog.HeaderFileReads == readsBefore + 1);
                    CompanionCatalog.ReadHeaderName(headerXml);
                    CompanionCatalog.ReadHeaderName(headerXml);
                    Check("header: repeat looks at an unchanged file do not read it again",
                        CompanionCatalog.HeaderFileReads == readsBefore + 1);
                    // A rewrite is a MISS: the key is the file's write time and length, so the same path
                    // with new content is read again, and the new name comes back.
                    File.WriteAllText(headerXml,
                        "<?xml version=\"1.0\"?><animations><header><petname>Renamed</petname></header></animations>");
                    File.SetLastWriteTimeUtc(headerXml, File.GetLastWriteTimeUtc(headerXml).AddMinutes(1));
                    Check("header: a rewritten file is read again and its new name comes back",
                        CompanionCatalog.ReadHeaderName(headerXml) == "Renamed" &&
                        CompanionCatalog.HeaderFileReads == readsBefore + 2);
                    // BEHAVIOURAL, not definitional (RA-258): the old line compared HeaderReadBoundChars with the
                    // expression it is defined from, so no change to MaximumIconBytes could fail it. A header
                    // carrying an icon of exactly MaximumIconBytes (as base64) ahead of its petname is the case
                    // the bound exists for, and the name must still be found behind it.
                    string largestIconXml = Path.Combine(headerDir, "largest-icon.xml");
                    File.WriteAllText(largestIconXml,
                        "<?xml version=\"1.0\"?><animations><header><author>x</author><icon>" +
                        Convert.ToBase64String(new byte[CompanionXmlValidator.MaximumIconBytes]) +
                        "</icon><petname>Behind Icon</petname></header><image></image></animations>");
                    Check("header: a petname behind the largest legal icon is still found",
                        CompanionCatalog.ReadHeaderName(largestIconXml) == "Behind Icon");
                }
                finally { try { Directory.Delete(headerDir, true); } catch { } }

                // Settings writes coalesce inside a batch (F361): N setters, ONE durable write, and a
                // failed commit rolls every one of them back. Stated as a COUNT of writes through the
                // store's own counter, never as a timing.
                string batchDir = Path.Combine(Path.GetTempPath(), "dp-batchprobe-selftest-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(batchDir);
                    var store = new AppSettingsStore(Path.Combine(batchDir, "settings.json"), new string[0]);
                    var data = new LocalData(store);
                    int writesBefore = store.DurableWrites;
                    data.SetVolume(0.4); data.SetMultiscreen(true); data.SetSpeechDuration(9);
                    Check("batch: WITNESS three setters outside a batch are three durable writes",
                        store.DurableWrites == writesBefore + 3);
                    writesBefore = store.DurableWrites;
                    bool committed;
                    using (LocalData.Batch batch = data.BeginBatch(reapplyUnchanged: false))
                    {
                        data.SetVolume(0.5); data.SetMultiscreen(false); data.SetSpeechDuration(11); data.SetSuppressRepeats(false);
                        Check("batch: setters inside a batch write nothing yet", store.DurableWrites == writesBefore);
                        committed = batch.Commit();
                    }
                    Check("batch: Commit is ONE durable write for every setter in the batch",
                        committed && store.DurableWrites == writesBefore + 1);
                    Check("batch: ...and the values are what was set",
                        Math.Abs(data.GetVolume() - 0.5f) < 0.001f && !data.GetMultiscreen() && data.GetSpeechDuration() == 11);
                    // Abandoned without Commit: nothing written, every setter rolled back.
                    writesBefore = store.DurableWrites;
                    using (data.BeginBatch(reapplyUnchanged: false)) { data.SetSpeechDuration(20); }
                    Check("batch: a batch disposed without Commit writes nothing and rolls its setters back",
                        store.DurableWrites == writesBefore && data.GetSpeechDuration() == 11);
                    // A commit the store refuses rolls back too: the file is held open with no sharing, so
                    // the atomic replace cannot land.
                    using (new FileStream(Path.Combine(batchDir, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None))
                    using (LocalData.Batch batch = data.BeginBatch(reapplyUnchanged: false))
                    {
                        data.SetSpeechDuration(25);
                        Check("batch: a Commit the store cannot complete answers false and rolls back",
                            !batch.Commit() && data.GetSpeechDuration() == 11 && store.DurableWrites == writesBefore);
                    }

                    // A setter from ANOTHER thread while a batch is open writes through at once, carrying its
                    // own value and not the batch's uncommitted setters, and a rollback keeps it (RA-305,
                    // RA-306, RA-307). Until 2026-10-01 the write-through saved the LIVE document, so the
                    // batch's values reached disk ahead of their Commit, and the rollback restored the
                    // pre-batch snapshot, so a pool-thread stamp was lost from memory.
                    string batchFile = Path.Combine(batchDir, "settings.json");
                    writesBefore = store.DurableWrites;
                    using (data.BeginBatch(reapplyUnchanged: false))
                    {
                        data.SetSpeechDuration(13);
                        bool stamped = System.Threading.Tasks.Task.Run(() => data.SetMultiscreen(true)).GetAwaiter().GetResult();
                        AppSettingsDocument onDisk = new AppSettingsStore(batchFile, new string[0]).Load();
                        Check("batch: a setter from another thread writes through at once",
                            stamped && store.DurableWrites == writesBefore + 1);
                        Check("batch: ...carrying its own value", onDisk.MultiScreen);
                        Check("batch: ...and not the batch's uncommitted setters", onDisk.SpeechDurationSeconds == 11);
                        Check("batch: WITNESS the owner thread still sees its uncommitted value", data.GetSpeechDuration() == 13);
                    }
                    Check("batch: a rollback keeps the other thread's write-through in memory",
                        data.GetMultiscreen() && data.GetSpeechDuration() == 11);
                    data.SetVolume(0.6);
                    Check("batch: ...and the next write keeps it on disk",
                        new AppSettingsStore(batchFile, new string[0]).Load().MultiScreen);

                    // An inner scope disposed without Commit poisons the outermost (RA-308): its Commit answers
                    // false and rolls every setter back, because a nested scope abandoned halfway cannot be
                    // separated from the outer scope's own changes. Until 2026-10-01 the inner setters stayed
                    // applied and the outermost Commit wrote them.
                    writesBefore = store.DurableWrites;
                    bool outerCommitted;
                    using (LocalData.Batch outer = data.BeginBatch(reapplyUnchanged: false))
                    {
                        data.SetSpeechDuration(17);
                        using (data.BeginBatch(reapplyUnchanged: false)) { data.SetSuppressRepeats(true); }   // the abandoned inner scope
                        outerCommitted = outer.Commit();
                    }
                    Check("batch: an inner scope abandoned without Commit fails the outermost Commit and rolls everything back",
                        !outerCommitted && data.GetSpeechDuration() == 11 && store.DurableWrites == writesBefore);
                    using (LocalData.Batch outer = data.BeginBatch(reapplyUnchanged: false))
                    {
                        data.SetSpeechDuration(17);
                        using (LocalData.Batch inner = data.BeginBatch(reapplyUnchanged: false)) { data.SetSuppressRepeats(true); inner.Commit(); }
                        outerCommitted = outer.Commit();
                    }
                    Check("batch: WITNESS a nested scope that commits lets the outermost write once",
                        outerCommitted && data.GetSpeechDuration() == 17 && store.DurableWrites == writesBefore + 1);
                }
                finally { try { Directory.Delete(batchDir, true); } catch { } }

                // The no-stage loader block (F318: TryReadXml(xml, false) and ReadPngSize) stood here until
                // RA-270 / RA-272 removed the overload it probed: no production caller, PetStudio adopting the
                // validator's parse instead (F155), and a probe that existed only to prove the path it pinned.

                // ---- lane fix/host: the chooser evaluates nothing (F241) ----
                // The consumer, FormCompanion.SetNewAnimationCore, evaluates its own copy for the pet's screen;
                // the chooser's own pass against the primary screen was discarded. Counted, not timed.
                using (var chooserXml = new Xml(1.0))
                {
                    string chooserError;
                    if (chooserXml.TryReadXml(bundledXml, out chooserError))
                    {
                        var chooserAnimations = new Animations(chooserXml);
                        try
                        {
                            chooserXml.LoadAnimations(chooserAnimations);
                            int from = -1;
                            foreach (var pair in chooserAnimations.SheepAnimations)
                                if (pair.Value.EndAnimation != null && pair.Value.EndAnimation.Count > 0) { from = pair.Key; break; }
                            int evaluationsBefore = TAnimation.EvaluationCount;
                            int chosen = from < 0 ? -1 : chooserAnimations.SetNextSequenceAnimation(from, TNextAnimation.TOnly.NONE);
                            Check("chooser: WITNESS the bundled pet has a sequence edge to follow", chosen > 0);
                            Check("chooser: choosing the next animation evaluates no expression",
                                TAnimation.EvaluationCount == evaluationsBefore);
                            TAnimation consumerCopy = chooserAnimations.GetAnimation(chosen);
                            consumerCopy.UpdateValues(0);
                            Check("chooser: WITNESS the consumer's own evaluation is counted",
                                TAnimation.EvaluationCount == evaluationsBefore + 1);
                        }
                        finally { chooserAnimations.Dispose(); }
                    }
                    else Check("chooser: the bundled pet loads for the chooser probe: " + chooserError, false);
                }

                // ---- lane fix/host: the drag-drop read is sized from the file (F271) ----
                // The buffer is the file's length plus a sentinel, clamped to one over the limit; a file over
                // the limit is still refused. Allocation is COUNTED through the GC, never timed.
                int maximumXmlBytes = CompanionXmlValidator.MaximumXmlBytes;
                Check("drop read: capacity is the stream's length plus one sentinel byte",
                    FormCompanion.BoundedReadCapacity(new MemoryStream(new byte[100000]), maximumXmlBytes) == 100001);
                Check("drop read: ...never below the 4 KB floor",
                    FormCompanion.BoundedReadCapacity(new MemoryStream(new byte[10]), maximumXmlBytes) == 4096);
                string dropDir = Path.Combine(Path.GetTempPath(), "dp-dropprobe-selftest-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(dropDir);
                    MethodInfo readBoundedPet = Require(typeof(FormCompanion).GetMethod("ReadBoundedPetXml", NpStatic), "FormCompanion.ReadBoundedPetXml(string)");
                    string smallPet = Path.Combine(dropDir, "small.xml");
                    File.WriteAllText(smallPet, "<?xml version=\"1.0\"?><animations>" + new string('x', 2000) + "</animations>");
                    long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                    string readBack = (string)readBoundedPet.Invoke(null, new object[] { smallPet });
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                    Check("drop read: a 2 KB pet reads back intact", readBack != null && readBack.EndsWith("</animations>", StringComparison.Ordinal));
                    Check("drop read: ...allocating under 1 MiB for it, not the 12 MiB ceiling (allocated " + allocated + ")",
                        allocated < 1024 * 1024);
                    string oversizePet = Path.Combine(dropDir, "oversize.xml");
                    using (var oversize = new FileStream(oversizePet, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    {
                        oversize.SetLength((long)maximumXmlBytes + 1);
                        Check("drop read: capacity clamps to one over the limit",
                            FormCompanion.BoundedReadCapacity(oversize, maximumXmlBytes) == (long)maximumXmlBytes + 1);
                    }
                    string refusal = null;
                    try { readBoundedPet.Invoke(null, new object[] { oversizePet }); }
                    catch (TargetInvocationException tie) { if (tie.InnerException is InvalidDataException) refusal = tie.InnerException.Message; }
                    Check("drop read: a file one byte over the limit is refused (" + refusal + ")",
                        refusal != null && refusal.IndexOf("12 MiB", StringComparison.Ordinal) >= 0);
                    // The sentinel through the read loop itself: a stream that claims 100 bytes and holds one
                    // over the limit (a file that grew after it was opened) is read to the sentinel, the
                    // buffer growing to the clamp and no further, and the total comes back over the bound.
                    using (var grown = new UnderstatedLengthStream(new byte[maximumXmlBytes + 1], 100))
                    {
                        byte[] grownBytes;
                        int grownTotal = FormCompanion.ReadBoundedBytes(grown, maximumXmlBytes, out grownBytes);
                        Check("drop read: a stream that grows past the limit while read is still caught by the sentinel",
                            grownTotal == maximumXmlBytes + 1 && grownBytes.Length == maximumXmlBytes + 1);
                    }
                    using (var exact = new MemoryStream(new byte[2048]))
                    {
                        byte[] exactBytes;
                        int exactTotal = FormCompanion.ReadBoundedBytes(exact, maximumXmlBytes, out exactBytes);
                        Check("drop read: WITNESS a 2 KB stream reads whole into the 4 KB floor without growing",
                            exactTotal == 2048 && exactBytes.Length == 4096);
                    }
                }
                finally { try { Directory.Delete(dropDir, true); } catch { } }

                // ---- lane fix/host: tray item trees dispose their Images and children (F255, F256) ----
                {
                    // Disposal is witnessed through the Disposed EVENT: ToolStripItem.IsDisposed is not set
                    // by every Dispose path, so counting the event is the answer that cannot be mistaken.
                    int disposedEvents = 0;
                    EventHandler countDisposed = delegate { disposedEvents++; };
                    var treeParent = new ToolStripMenuItem("parent");
                    var treeChild = new ToolStripMenuItem("child");
                    var childImage = new Bitmap(4, 4);
                    treeChild.Image = childImage;
                    var treeGrandchild = new ToolStripMenuItem("grandchild");
                    treeParent.Disposed += countDisposed; treeChild.Disposed += countDisposed; treeGrandchild.Disposed += countDisposed;
                    treeChild.DropDownItems.Add(treeGrandchild);
                    treeParent.DropDownItems.Add(treeChild);
                    ContextMenus.DisposeItemTree(treeParent);
                    bool imageDisposed;
                    try { int unused = childImage.Width; imageDisposed = unused < 0; }
                    catch (ArgumentException) { imageDisposed = true; }
                    Check("tray: disposing an item tree disposes a submenu child's Image", imageDisposed);
                    Check("tray: ...and every item in the tree (" + disposedEvents + " of 3 disposed)", disposedEvents == 3);
                    disposedEvents = 0;
                    var treeOwner = new ToolStripMenuItem("owner");
                    var rowA = new ToolStripMenuItem("a");
                    var rowB = new ToolStripMenuItem("b");
                    rowA.Disposed += countDisposed; rowB.Disposed += countDisposed;
                    treeOwner.DropDownItems.Add(rowA);
                    treeOwner.DropDownItems.Add(rowB);
                    ContextMenus.ClearAndDispose(treeOwner.DropDownItems);
                    Check("tray: ClearAndDispose empties the drop-down AND disposes what was in it (" + disposedEvents + " of 2 disposed)",
                        treeOwner.DropDownItems.Count == 0 && disposedEvents == 2);
                    treeOwner.Dispose();
                }

                // ---- lane fix/host: a root that cannot be listed is a failed wipe (F260) ----
                {
                    var resetLog = new System.Collections.Generic.List<string>();
                    int listingFailures = 0;
                    string[] listed = FactoryReset.SafeList(delegate { throw new IOException("locked"); }, "the files of a probe", resetLog, ref listingFailures);
                    Check("reset: a listing that throws counts as a failure and is logged",
                        listed != null && listed.Length == 0 && listingFailures == 1 &&
                        resetLog.Count == 1 && resetLog[0].IndexOf("could not list", StringComparison.Ordinal) >= 0);
                    listingFailures = 0;
                    listed = FactoryReset.SafeList(delegate { return new[] { "a" }; }, "the files of a probe", resetLog, ref listingFailures);
                    Check("reset: WITNESS a listing that succeeds counts nothing", listed.Length == 1 && listingFailures == 0);
                }

                // ---- lane fix/host: the debug window caps its rows (F273) and hands text over by file (F274) ----
                using (var debugWindow = new FormDebug())
                {
                    for (int row = 0; row < FormDebug.MaxRows + 25; row++)
                        debugWindow.AddDebugInfo(StartUp.DEBUG_TYPE.error, "row " + row);
                    Check("debug: the row count is capped at MaxRows (" + debugWindow.RowCount + ")",
                        debugWindow.RowCount == FormDebug.MaxRows);
                }
                {
                    string written = FormDebug.WriteDebugText("selftest/probe", "hello é");
                    Check("debug: the text goes to one per-kind file under TEMP with a sanitised name",
                        File.Exists(written) && Path.GetFileName(written) == "dp-debug-selftest-probe.txt" &&
                        File.ReadAllText(written) == "hello é");
                    try { File.Delete(written); } catch { }
                }

                // ---- lane fix/host: the DOT export escapes names (F325) ----
                {
                    var dotRoot = new XmlData.RootNode
                    {
                        Header = new XmlData.HeaderNode { Title = "t" },
                        Animations = new XmlData.AnimationsNode
                        {
                            Animation = new[]
                            {
                                new XmlData.AnimationNode
                                {
                                    Id = 1, Name = "say \"hi\" \\ bye",
                                    Sequence = new XmlData.SequenceNode { Next = new[] { new XmlData.NextNode { Value = 2, Probability = 100 } } },
                                },
                                new XmlData.AnimationNode { Id = 2, Name = "plain" },
                            },
                        },
                    };
                    string dot = DesktopAICompanion.Tools.XmlToDot.ProcessXml(dotRoot);
                    Check("dot: a quote and a backslash in an animation name are escaped in the label",
                        dot != null && dot.IndexOf("label=\"say \\\"hi\\\" \\\\ bye (1)\"", StringComparison.Ordinal) >= 0);
                    Check("dot: WITNESS the raw name is not emitted verbatim",
                        dot != null && dot.IndexOf("label=\"say \"hi\"", StringComparison.Ordinal) < 0);
                    Check("dot: an animation with no sequence is exported without throwing",
                        dot != null && dot.IndexOf("anim_2 [ label=\"plain (2)\" ]", StringComparison.Ordinal) >= 0);
                    Check("dot: the sequence edge is present", dot != null && dot.IndexOf("anim_1 -> anim_2", StringComparison.Ordinal) >= 0);
                }

                // ---- FACTORY RESET ----
                // The installer's "clear all settings and modules" empties directories. The only failure
                // that matters is emptying the WRONG one, so the refusal rules are asserted directly and
                // each dangerous shape gets its own case rather than one blanket "handles bad input".
                string why;
                Check("reset: refuses an empty path", !FactoryReset.IsSafeToWipe("", out why));
                Check("reset: refuses null", !FactoryReset.IsSafeToWipe(null, out why));
                Check("reset: refuses whitespace", !FactoryReset.IsSafeToWipe("   ", out why));
                Check("reset: refuses a drive root", !FactoryReset.IsSafeToWipe(@"C:\", out why));
                Check("reset: refuses a drive root without the slash", !FactoryReset.IsSafeToWipe(@"C:", out why));
                Check("reset: refuses one level below the root", !FactoryReset.IsSafeToWipe(@"C:\Users", out why));
                Check("reset: refuses a relative path", !FactoryReset.IsSafeToWipe("data", out why));
                foreach (Environment.SpecialFolder guarded in new[]
                {
                    Environment.SpecialFolder.UserProfile,
                    Environment.SpecialFolder.MyDocuments,
                    Environment.SpecialFolder.Desktop,
                    Environment.SpecialFolder.LocalApplicationData,
                    Environment.SpecialFolder.ApplicationData,
                })
                {
                    string p = Environment.GetFolderPath(guarded);
                    if (string.IsNullOrEmpty(p)) continue;
                    Check("reset: refuses " + guarded, !FactoryReset.IsSafeToWipe(p, out why));
                    // ...and with a trailing separator, which is a different string and the same folder.
                    Check("reset: refuses " + guarded + " with a trailing slash",
                        !FactoryReset.IsSafeToWipe(p + Path.DirectorySeparatorChar, out why));
                }
                // The two it MUST allow, or the feature silently does nothing.
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(localAppData))
                    Check("reset: allows the app's own data root under LocalAppData",
                        FactoryReset.IsSafeToWipe(Path.Combine(localAppData, "DesktopAICompanion"), out why));
                Check("reset: allows a modules folder beside the exe",
                    FactoryReset.IsSafeToWipe(Path.Combine(AppContext.BaseDirectory, "modules"), out why));
                Check("reset: a refusal always says why",
                    !FactoryReset.IsSafeToWipe(@"C:\", out why) && !string.IsNullOrEmpty(why));

                // ---- APP UPDATE CHECK ----
                // Version comparison read as text gets 1.9.10 vs 1.9.9 backwards, which is exactly the pair
                // this project is about to hit. All pure, so it is checked here rather than against a network.
                Check("update: a higher patch is newer",
                    AppUpdateCheck.IsNewer("1.9.8", "1.9.7"));
                Check("update: 1.9.10 beats 1.9.9 (string compare gets this wrong)",
                    AppUpdateCheck.IsNewer("1.9.10", "1.9.9"));
                Check("update: the same version is not newer",
                    !AppUpdateCheck.IsNewer("1.9.7", "1.9.7"));
                Check("update: an older version is not newer",
                    !AppUpdateCheck.IsNewer("1.9.6", "1.9.7"));
                Check("update: missing components count as zero, so 1.9 == 1.9.0",
                    !AppUpdateCheck.IsNewer("1.9", "1.9.0") && !AppUpdateCheck.IsNewer("1.9.0", "1.9"));
                Check("update: a 4th component still compares",
                    AppUpdateCheck.IsNewer("1.9.7.1", "1.9.7"));
                // Garbage must never nag: a mangled catalog is a silent no-answer, not a phantom update.
                Check("update: unparseable text never claims an update",
                    !AppUpdateCheck.IsNewer("banana", "1.9.7") &&
                    !AppUpdateCheck.IsNewer("1.9.8-beta", "1.9.7") &&
                    !AppUpdateCheck.IsNewer("", "1.9.7") &&
                    !AppUpdateCheck.IsNewer(null, "1.9.7"));
                Check("update: a leading v is tolerated (tags carry one)",
                    AppUpdateCheck.IsNewer("v1.9.8", "1.9.7"));

                // The throttle. "At most once a week" is the whole consent story for an unprompted request.
                DateTimeOffset now = new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);
                Check("update: disabled never checks",
                    !AppUpdateCheck.ShouldCheck(false, DateTimeOffset.MinValue, now));
                Check("update: never checked before does check",
                    AppUpdateCheck.ShouldCheck(true, DateTimeOffset.MinValue, now));
                // WEEKLY, matching the module and companion checks rather than being twelve times chattier
                // than the pane next to it claims. This was an hour, for a real reason kept in the comment
                // on CheckInterval: the stamp is written even on a NEGATIVE answer, so a long interval
                // blinds a fresh install. The escape hatch is what makes a week acceptable -- opening
                // Preferences re-checks on a one-minute floor, asserted below -- not the interval itself.
                Check("update: checked 8 days ago re-checks",
                    AppUpdateCheck.ShouldCheck(true, now.AddDays(-8), now));
                Check("update: checked 6 days ago does not re-check",
                    !AppUpdateCheck.ShouldCheck(true, now.AddDays(-6), now));
                Check("update: the launch interval is weekly, matching content",
                    AppUpdateCheck.CheckInterval == AppUpdateCheck.ContentInterval &&
                    AppUpdateCheck.CheckInterval == TimeSpan.FromDays(7));
                // Opening Preferences is an explicit "tell me" and may refresh sooner, because the footer is
                // the only surface the answer ever appears on. A floor stops it spinning on open/close.
                Check("update: opening Preferences may refresh inside the launch interval",
                    AppUpdateCheck.ShouldCheck(true, now.AddMinutes(-5), now, AppUpdateCheck.InteractiveInterval));
                Check("update: an interactive refresh still has a floor",
                    !AppUpdateCheck.ShouldCheck(true, now.AddSeconds(-10), now, AppUpdateCheck.InteractiveInterval));
                Check("update: the interactive floor is shorter than the launch interval",
                    AppUpdateCheck.InteractiveInterval < AppUpdateCheck.CheckInterval);
                // A clock that jumped backwards must not lock the check out until the future arrives.
                Check("update: a future stamp is treated as never checked",
                    AppUpdateCheck.ShouldCheck(true, now.AddDays(30), now));

                // What the footer renders. The arrow form is the clickable state; anything else is the plain
                // muted stamp, so "no update" and "garbled answer" look identical to the user.
                Check("update: the footer offers the jump when newer",
                    AppUpdateCheck.FooterText("1.9.7", "1.9.8") == "1.9.7 → 1.9.8" &&
                    AppUpdateCheck.OffersUpdate("1.9.7", "1.9.8"));
                Check("update: the footer is the plain version when current",
                    AppUpdateCheck.FooterText("1.9.7", "") == "v1.9.7" &&
                    !AppUpdateCheck.OffersUpdate("1.9.7", "") &&
                    AppUpdateCheck.FooterText("1.9.7", "1.9.6") == "v1.9.7");

                // Reading the version out of the catalog. Absent block = an older catalog = nothing to report.
                Check("update: the catalog's app.version is read",
                    RemoteCatalogClient.ParseAppVersion("{\"app\":{\"version\":\"1.9.8\"}}") == "1.9.8");
                Check("update: a catalog with no app block reports nothing",
                    RemoteCatalogClient.ParseAppVersion("{\"pets\":[]}") == "" &&
                    RemoteCatalogClient.ParseAppVersion("{}") == "" &&
                    RemoteCatalogClient.ParseAppVersion("not json at all") == "" &&
                    RemoteCatalogClient.ParseAppVersion("") == "");
                Check("update: a non-string version is refused rather than coerced",
                    RemoteCatalogClient.ParseAppVersion("{\"app\":{\"version\":19.8}}") == "");
                // ---- lane bl/d round 2 ---- N-bd-host-policy-1-07: an exception no catch takes is named and ends the process
                // with exit 70. The probe is this exe, launched with --last-chance-selftest, which throws on a worker thread
                // through the handler Main installs first: the real registration and the real handler, not a call to it.
                string lastChance;
                try
                {
                    var probe = new System.Diagnostics.ProcessStartInfo(System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName, LastChance.SelfTestFlag)
                    {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
                        StandardErrorEncoding = System.Text.Encoding.UTF8, StandardOutputEncoding = System.Text.Encoding.UTF8,
                    };
                    using (System.Diagnostics.Process child = System.Diagnostics.Process.Start(probe))
                    {
                        System.Threading.Tasks.Task<string> err = child.StandardError.ReadToEndAsync();
                        child.StandardOutput.ReadToEndAsync();
                        bool exited = child.WaitForExit(30000);
                        if (!exited) { try { child.Kill(); } catch { } }
                        lastChance = (exited ? "exit " + child.ExitCode : "did not exit") + ", said: " + (err.Wait(5000) ? err.Result.Trim() : "(nothing)");
                    }
                }
                catch (Exception ex) { lastChance = "could not run the probe: " + ex.GetType().Name; }
                string lastChanceWant = "exit 70, said: " + LastChance.Describe(new InvalidOperationException(LastChance.ProbeMessage));
                Check("last chance: an exception no catch takes is named on standard error and ends the process with exit 70 (" +
                      lastChanceWant + " expected; got " + lastChance + ")",
                    lastChance == lastChanceWant);

                // ---- lane bl/d ----
                // N-bd-w6-docs-1-04 (owner decision): the weekly companion check TELLS the user, with the count, and says
                // nothing when every companion is current.
                string[] petBalloonOne = StartUp.PetUpdateBalloon(1), petBalloonThree = StartUp.PetUpdateBalloon(3);
                string petBalloons = (StartUp.PetUpdateBalloon(0) == null ? "none" : "a balloon") + " / " +
                    (petBalloonOne == null ? "none" : petBalloonOne[0] + ": " + petBalloonOne[1]) + " / " +
                    (petBalloonThree == null ? "none" : petBalloonThree[1]);
                Check("update: the weekly companion check announces newer companions with their count, and nothing when all are current (" +
                      petBalloons + ")",
                    petBalloons == "none / Companion update available: 1 companion has a newer version — click here to open Settings, " +
                                   "Companions. / 3 companions have a newer version — click here to open Settings, Companions.");

                // LETTING GO. The underside grip pins y to 0 and BOTH of its release conditions test y, so
                // anything that keeps the grip while wanting to move vertically is stuck for ever. That
                // shipped: a pet reaching `fall` through a ceiling pose's own <next> edge (weight 25 of 105 on
                // every pass) hung under the window playing the falling animation and never came down.
                Check("release: entering fall drops a grip on every side",
                    FormCompanion.GripMustRelease(FormCompanion.WindowGrip.Bottom, true, 0, 0) &&
                    FormCompanion.GripMustRelease(FormCompanion.WindowGrip.Left, true, 0, 0) &&
                    FormCompanion.GripMustRelease(FormCompanion.WindowGrip.Right, true, 0, 0));
                // The structural half: ANY vertically-moving animation, not just fall, because the pin is what
                // makes it a trap rather than the animation's name.
                Check("release: an underside grip cannot survive vertical motion",
                    FormCompanion.GripMustRelease(FormCompanion.WindowGrip.Bottom, false, 10, 10) &&
                    FormCompanion.GripMustRelease(FormCompanion.WindowGrip.Bottom, false, 0, 20) &&
                    FormCompanion.GripMustRelease(FormCompanion.WindowGrip.Bottom, false, -5, 0));
                // ...and a genuine hanging pose keeps hold, or the feature would be gone rather than fixed.
                Check("release: a hanging pose (vy = 0) keeps its underside grip",
                    !FormCompanion.GripMustRelease(FormCompanion.WindowGrip.Bottom, false, 0, 0));
                // Climbing DOWN a window's side is vertical by design, and that branch does not pin y, so it
                // self-heals through its own gripRect.Bottom test. Releasing here would delete Phase D.
                Check("release: a side grip survives vertical motion (climbing down is the point)",
                    !FormCompanion.GripMustRelease(FormCompanion.WindowGrip.Left, false, 10, 10) &&
                    !FormCompanion.GripMustRelease(FormCompanion.WindowGrip.Right, false, 0, 20));
                Check("release: with no grip there is nothing to release",
                    !FormCompanion.GripMustRelease(FormCompanion.WindowGrip.None, true, 10, 10) &&
                    !FormCompanion.GripMustRelease(FormCompanion.WindowGrip.None, false, 0, 0));

                // PERMISSION WIDENING ON UPDATE. ModulePermissions' own doc block promises that "a
                // module that later widens its set re-prompts rather than widening silently", which is
                // the justification for a model that is disclosure rather than containment. It had no
                // implementation at all until 2026-09-17: the "wants: ..." line was rendered on the
                // pre-install row only, and neither the update path nor the background scan compared
                // the sets, so an update could add AgentTranscripts -- the most sensitive read here --
                // with no more ceremony than a version bump.
                //
                // Pure, so the whole table is asserted without a window. Both directions matter: a
                // check that only fires on a widening is satisfied by a function that fires on
                // EVERYTHING, and one that only checks the silent case is satisfied by a function that
                // never fires at all, which is the state this is fixing.
                const DesktopAICompanion.Modules.ModulePermissions speechStorage = DesktopAICompanion.Modules.ModulePermissions.Speech | DesktopAICompanion.Modules.ModulePermissions.Storage;
                Check("consent: an update asking for nothing new is silent",
                    DesktopAICompanion.Plugins.ModulePermissionConsent.NewlyRequested(speechStorage, speechStorage)
                        == DesktopAICompanion.Modules.ModulePermissions.None);
                Check("consent: WITNESS adding AgentTranscripts is reported as newly requested",
                    DesktopAICompanion.Plugins.ModulePermissionConsent.NewlyRequested(
                        speechStorage, speechStorage | DesktopAICompanion.Modules.ModulePermissions.AgentTranscripts)
                        == DesktopAICompanion.Modules.ModulePermissions.AgentTranscripts);
                Check("consent: only the ADDED flags are reported, not the whole new set",
                    DesktopAICompanion.Plugins.ModulePermissionConsent.NewlyRequested(
                        DesktopAICompanion.Modules.ModulePermissions.Speech, speechStorage | DesktopAICompanion.Modules.ModulePermissions.Microphone)
                        == (DesktopAICompanion.Modules.ModulePermissions.Storage | DesktopAICompanion.Modules.ModulePermissions.Microphone));
                // A narrowing is strictly less alarming and must not prompt, or every update that
                // tidies a declaration costs the user a dialog.
                Check("consent: DROPPING a permission is not a widening",
                    DesktopAICompanion.Plugins.ModulePermissionConsent.NewlyRequested(speechStorage, DesktopAICompanion.Modules.ModulePermissions.Speech)
                        == DesktopAICompanion.Modules.ModulePermissions.None);
                Check("consent: an update to a module that declared nothing reports the whole set",
                    DesktopAICompanion.Plugins.ModulePermissionConsent.NewlyRequested(DesktopAICompanion.Modules.ModulePermissions.None, speechStorage)
                        == speechStorage);
                // The prompt has to NAME what changed. A correct diff behind a message that does not
                // say what it found is still a silent widening from the reader's side. And it must
                // name it: a flags enum renders an unknown bit as a number, and asking a user to
                // approve "4096" is worse than not asking.
                string promptText = DesktopAICompanion.Plugins.ModulePermissionConsent.PromptText(
                    "Some Module", "2.0.0", DesktopAICompanion.Modules.ModulePermissions.AgentTranscripts | DesktopAICompanion.Modules.ModulePermissions.Microphone);
                Check("consent: WITNESS the prompt names the module, the version and every added flag",
                    promptText.Contains("Some Module") && promptText.Contains("2.0.0")
                    && promptText.Contains("AgentTranscripts") && promptText.Contains("Microphone"));
                Check("consent: the prompt says the flags are not enforced, because they are not",
                    promptText.IndexOf("enforce", StringComparison.OrdinalIgnoreCase) >= 0);
                Check("consent: Describe never renders a bare number",
                    DesktopAICompanion.Plugins.ModulePermissionConsent.Describe(DesktopAICompanion.Modules.ModulePermissions.Speech) == "Speech"
                    && DesktopAICompanion.Plugins.ModulePermissionConsent.Describe(DesktopAICompanion.Modules.ModulePermissions.None) == "");

                // PET FRESHNESS. The Pets pane used to diff the catalog by ID alone, so a pet you already had
                // was filtered out however much its CONTENT had changed: a corrected pet reached new downloads
                // only, and the pane reported "you already have every available pet" for ever. There is no
                // version field on a pet, so the comparison is the catalog's own sha256 against the installed
                // file -- which is exact, because the installer writes the very bytes the hash was verified
                // against. The whole table is asserted here; every input is a value, so none of it needs a
                // disk or a network.
                const string A = "aaaa", B = "bbbb";
                Check("freshness: an uninstalled pet is a download, not an update",
                    CompanionProvenance.Classify("", A, "") == CompanionFreshness.NotInstalled);
                Check("freshness: matching the catalog is up to date",
                    CompanionProvenance.Classify(A, A, A) == CompanionFreshness.UpToDate &&
                    CompanionProvenance.Classify(A, A, "") == CompanionFreshness.UpToDate);
                // The case the whole feature exists for: content changed under an id that is already installed.
                Check("freshness: differing from the catalog while matching the stamp is a clean update",
                    CompanionProvenance.Classify(A, B, A) == CompanionFreshness.UpdateAvailable);
                Check("freshness: differing from BOTH means the user edited it",
                    CompanionProvenance.Classify(A, B, "cccc") == CompanionFreshness.LocallyModified);
                // Absent provenance must NOT be assumed safe. A pet placed by hand or authored in Companion Studio
                // has no stamp, and quietly overwriting it would be the one unrecoverable thing here.
                Check("freshness: no stamp is unknown provenance, not a clean update",
                    CompanionProvenance.Classify(A, B, "") == CompanionFreshness.UnknownProvenance);
                // A pet the catalog does not list is not out of date, it is simply not ours; offering to
                // "update" it would offer to replace it with nothing.
                Check("freshness: a pet absent from the catalog is left alone",
                    CompanionProvenance.Classify(A, "", "") == CompanionFreshness.UpToDate);
                Check("freshness: hashes compare case- and whitespace-insensitively",
                    CompanionProvenance.Classify(" AAAA ", "aaaa", "") == CompanionFreshness.UpToDate);

                // ...and the COMPOSITION the panes and the weekly check actually call, which the pure
                // table above cannot reach. CompanionProvenance.StaleInstalled walks the writable
                // library, classifies each catalog pet once, and returns the stale ones WITH the
                // classification -- so the Pets pane can describe a card without hashing the file a
                // second time. Added 2026-09-17 with that refactor, because the only evidence it
                // worked was the live log line "every installed pet is current", which is a line that
                // cannot fail: a function returning an empty set logs identically to a correct one on
                // a machine where nothing is stale, and the failure mode is silently never offering a
                // pet update again (regression watchlist #12, which already shipped once).
                //
                // Both directions in one run, against the REAL library, read-only: a deliberately
                // wrong catalog hash must come back stale, and the file's true hash must not. One
                // without the other is degenerate -- "returns nothing" passes the negative alone, and
                // "returns everything" passes the positive alone.
                // The probe pet is CREATED here rather than borrowed from whatever the machine happens
                // to have installed. Reading an existing companion made this DEGRADED on every clean
                // machine and in CI -- which is where a check has to work -- and it made the result
                // depend on the tester's library. A fixed id, not a guid: a leftover after a crash is
                // then always the same single directory, and the next run removes it.
                const string probeId = "dp-freshness-probe";
                string probeDirectory = Path.Combine(AppPaths.LibraryPetsDirectory, probeId);
                string probeXml = Path.Combine(probeDirectory, "animations.xml");
                bool probeReady = false;
                try
                {
                    if (Directory.Exists(probeDirectory)) Directory.Delete(probeDirectory, true);
                    Directory.CreateDirectory(probeDirectory);
                    File.WriteAllText(probeXml, "<!-- freshness probe, written and removed by --hardening-selftest -->");
                    probeReady = File.Exists(probeXml);
                }
                catch (Exception ex)
                {
                    sb.AppendLine("NOTE: could not create the freshness probe: "
                                  + ex.GetType().Name + ": " + ex.Message);
                }

                if (!probeReady)
                {
                    // DEGRADED, said out loud on every run, never a silent skip. It is not a FAIL
                    // because an unwritable library is a legitimate state, but a reader must be able to
                    // tell a run that checked this from a run that could not.
                    sb.AppendLine("DEGRADED: the writable library could not be written, so the "
                                  + "stale-companion composition was NOT exercised "
                                  + "(StaleInstalled / StaleInstalledIds)");
                }
                else
                try
                {
                    string trueHash = CompanionProvenance.HashFile(probeXml);

                    var wrongCatalog = new RemoteCatalog();
                    wrongCatalog.Pets.Add(new CatalogCompanion { Id = probeId, Name = probeId, Sha256 = new string('0', 64) });
                    System.Collections.Generic.Dictionary<string, CompanionFreshness> wrongStale =
                        CompanionProvenance.StaleInstalled(wrongCatalog);
                    Check("freshness: an installed companion the catalog disagrees with comes back stale ("
                          + probeId + ")",
                        wrongStale.ContainsKey(probeId) && CompanionProvenance.IsStale(wrongStale[probeId]));
                    // The ids helper is now expressed in terms of the same walk, so the weekly check
                    // and the pane cannot disagree about what stale means. That is the whole reason it
                    // was not left as two loops.
                    System.Collections.Generic.List<string> wrongIds =
                        CompanionProvenance.StaleInstalledIds(wrongCatalog);
                    Check("freshness: StaleInstalledIds names exactly the set StaleInstalled classified",
                        wrongIds.Count == wrongStale.Count && wrongIds.Contains(probeId));

                    var trueCatalog = new RemoteCatalog();
                    trueCatalog.Pets.Add(new CatalogCompanion { Id = probeId, Name = probeId, Sha256 = trueHash });
                    Check("freshness: ...while the file's own hash is NOT offered as an update",
                        !CompanionProvenance.StaleInstalled(trueCatalog).ContainsKey(probeId)
                        && CompanionProvenance.StaleInstalledIds(trueCatalog).Count == 0);
                    Check("freshness: a catalog listing an id that is not in the library yields nothing",
                        CompanionProvenance.StaleInstalled(OneEntryCatalog("dp-not-installed-" + probeId)).Count == 0);
                }
                finally
                {
                    // Live verification data does not get left behind. The delete is asserted rather
                    // than hoped for, because a probe companion abandoned in the user's library would
                    // show up in their Companions pane as a pet they never installed.
                    try { if (Directory.Exists(probeDirectory)) Directory.Delete(probeDirectory, true); }
                    catch (Exception ex)
                    {
                        sb.AppendLine("NOTE: probe cleanup threw " + ex.GetType().Name + ": " + ex.Message);
                    }
                    Check("freshness: the probe companion was removed from the library",
                        !Directory.Exists(probeDirectory));
                }

                Check("freshness: exactly the three differing states are offered as updates",
                    CompanionProvenance.IsStale(CompanionFreshness.UpdateAvailable) &&
                    CompanionProvenance.IsStale(CompanionFreshness.LocallyModified) &&
                    CompanionProvenance.IsStale(CompanionFreshness.UnknownProvenance) &&
                    !CompanionProvenance.IsStale(CompanionFreshness.UpToDate) &&
                    !CompanionProvenance.IsStale(CompanionFreshness.NotInstalled));
                // The confirm prompt is driven by this, so a state that CAN lose work must be in it and a
                // state that cannot must not (or the update nags on every clean pet).
                Check("freshness: only the states that can lose work ask before overwriting",
                    CompanionProvenance.UpdateWouldDiscardChanges(CompanionFreshness.LocallyModified) &&
                    CompanionProvenance.UpdateWouldDiscardChanges(CompanionFreshness.UnknownProvenance) &&
                    !CompanionProvenance.UpdateWouldDiscardChanges(CompanionFreshness.UpdateAvailable) &&
                    !CompanionProvenance.UpdateWouldDiscardChanges(CompanionFreshness.UpToDate));
                // A warned state's wording has to actually warn, or the prompt is a shrug.
                Check("freshness: a warned state says the update replaces something",
                    CompanionProvenance.Describe(CompanionFreshness.LocallyModified).IndexOf("replaces", StringComparison.Ordinal) >= 0 &&
                    CompanionProvenance.Describe(CompanionFreshness.UnknownProvenance).IndexOf("replaces", StringComparison.Ordinal) >= 0 &&
                    CompanionProvenance.Describe(CompanionFreshness.UpdateAvailable).IndexOf("replaces", StringComparison.Ordinal) < 0);

                // Hashing agrees with itself across the two entry points, since the install path stamps from
                // the downloaded BYTES and the check path reads the FILE back.
                string probeDir = Path.Combine(Path.GetTempPath(), "dp-freshness-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(probeDir);
                    byte[] payload = Encoding.UTF8.GetBytes("<animations/>\n");
                    string probeFile = Path.Combine(probeDir, "animations.xml");
                    File.WriteAllBytes(probeFile, payload);
                    Check("freshness: hashing bytes and hashing the same file on disk agree",
                        CompanionProvenance.HashBytes(payload) == CompanionProvenance.HashFile(probeFile) &&
                        CompanionProvenance.HashBytes(payload).Length == 64);
                    CompanionProvenance.WriteStamp(probeDir, CompanionProvenance.HashBytes(payload));
                    Check("freshness: a written stamp reads back and classifies as up to date",
                        CompanionProvenance.ReadStamp(probeDir) == CompanionProvenance.HashBytes(payload) &&
                        CompanionProvenance.Classify(CompanionProvenance.HashFile(probeFile),
                            CompanionProvenance.HashBytes(payload), CompanionProvenance.ReadStamp(probeDir)) == CompanionFreshness.UpToDate);
                    // The stamp must not be mistaken for pet content by anything that scans the folder.
                    Check("freshness: the stamp is not named animations.xml",
                        CompanionProvenance.StampFileName != "animations.xml");
                    Check("freshness: a missing file and a missing stamp hash to empty, never throw",
                        CompanionProvenance.HashFile(Path.Combine(probeDir, "nope.xml")) == "" &&
                        CompanionProvenance.ReadStamp(Path.Combine(probeDir, "nodir")) == "");
                }
                finally
                {
                    try { if (Directory.Exists(probeDir)) Directory.Delete(probeDir, true); } catch { }
                }

                // ---- lane feature/stale-pet-xml ----
                // Which definition the default companion runs (ActiveCompanionSource, app 1.5.1).
                CheckActiveCompanionSource(Check, sb);
                CheckStartupDataRoot(Check);

                Check("launch switches: a misspelled self-test is refused",
                    Program.FindUnknownSwitch(new[] { "--hardening-selftes" }) == "--hardening-selftes");
                Check("launch switches: flags collapsed into one argument are refused",
                    Program.FindUnknownSwitch(new[] { "--hardening-selftest --audio-selftest" }) != null);
                Check("launch switches: an unknown flag beside reset is still refused before dispatch",
                    Program.FindUnknownSwitch(new[] { FactoryReset.Flag, "--typo" }) == "--typo");
                // N-bd-w7-host-1-01: a flag list that arrives as ONE argument starting with a quote, the shape a
                // PowerShell array takes through powershell.exe -File, started the full app in burn-down wave 7.
                const string quotedList = "'--hardening-selftest','--audio-selftest'";
                Check("launch switches: a quoted flag list collapsed into one argument is refused",
                    Program.FindUnknownSwitch(new[] { quotedList }) == quotedList &&
                    Program.FindUnknownSwitch(new[] { "\"--hardening-selftest\" \"--audio-selftest\"" }) != null &&
                    Program.FindUnknownSwitch(new[] { "fixture --hardening-selftest" }) != null &&
                    Program.FindUnknownSwitch(new[] { "--reopen-options=Modules --hardening-selftest" }) != null);
                Check("launch switches: a switch behind a leading quote or space is refused",
                    Program.FindUnknownSwitch(new[] { "\"--hardening-selftest\"" }) == "\"--hardening-selftest\"" &&
                    Program.FindUnknownSwitch(new[] { "'--hardening-selftest'" }) != null &&
                    Program.FindUnknownSwitch(new[] { "  --hardening-selftest" }) != null &&
                    Program.FindUnknownSwitch(new[] { "\" --hardening-selftest\"" }) != null);
                Check("launch switches: WITNESS a legacy companion input may hold a dash pair in its path, and a plain word is no switch",
                    Program.FindUnknownSwitch(new[] { "localxml=C:\\pets --old\\pet.xml", "LOCALXML='C:\\a','--b'",
                        "webxml=https://example.invalid/a --b", "install=x --y", "fixture", "'fixture'" }) == null);
                foreach (string emptyModuleArgument in new[] {
                    "--module-selftest=", "--module-selftest=   ", "--module-selftest=\t",
                    "--module-selftest=\"", "--module-selftest=\"\"", "--module-selftest=  \"\"  ",
                    "--module-selftest=\" \"" })
                    Check("launch switches: an empty module diagnostic is refused before normal or valid diagnostic dispatch",
                        Program.FindUnknownSwitch(new[] { emptyModuleArgument }) == emptyModuleArgument &&
                        Program.FindUnknownSwitch(new[] { "--hardening-selftest", emptyModuleArgument }) == emptyModuleArgument);
                Check("launch switches: normal launch and legacy XML arguments are accepted",
                    Program.FindUnknownSwitch(null) == null &&
                    Program.FindUnknownSwitch(new[] { "localxml=C:\\fixture.xml", "webxml=https://example.invalid/pet.xml", "install=x" }) == null);
                Check("launch switches: valid diagnostics and restart options remain accepted",
                    Program.FindUnknownSwitch(new[] { "--hardening-selftest", "--audio-selftest", "--module-selftest=fixture",
                        "--catalog-parse-file=C:\\fixture.json", "--reopen-options=modules", "--MODULE-SELFTEST=\"fixture\"" }) == null);
                // F-B19 (marathon 2026-12-01): the window self-test's documented modifier was refused at the front door, so
                // the pair exited 2 before the diagnostic or its scratch-keeping branch could run. It is a switch only
                // beside the diagnostic it modifies: alone it would start the full app, and a misspelling stays refused.
                {
                    string window = Shimeji.ShimejiWindowSelfTest.Flag, keep = Shimeji.ShimejiWindowSelfTest.KeepScratchFlag;
                    Check("launch switches: the window self-test's --keep-scratch is accepted beside it, in either order, and refused alone or misspelt",
                        Program.FindUnknownSwitch(new[] { window, keep }) == null &&
                        Program.FindUnknownSwitch(new[] { keep, window }) == null &&
                        Program.FindUnknownSwitch(new[] { keep }) == keep &&
                        Program.FindUnknownSwitch(new[] { "--hardening-selftest", keep }) == keep &&
                        Program.FindUnknownSwitch(new[] { window, "--keep-scratc" }) == "--keep-scratc");
                }

                // F-B20 (marathon 2026-12-01): a slot whose lock file cannot be opened for writing refuses the launch as surely
                // as a held one, and the refusal's follow-up probe tested a different file, so two read-only slot files (or
                // one beside a live instance) were reported as "already running" with no instance running. The probe runs on a
                // scratch root here, never the real data root; a held slot is a lock file open with no sharing, as a live
                // instance holds it (CrossSessionLock).
                {
                    string slotRoot = null;
                    try
                    {
                        slotRoot = Plugins.SelfTestScratch.Create("instance-slots");
                        string lock1 = Program.InstanceSlotPath(slotRoot, 1) + ".lock";
                        string lock2 = Program.InstanceSlotPath(slotRoot, 2) + ".lock";
                        File.WriteAllText(lock1, "");
                        File.WriteAllText(lock2, "");
                        string SlotProbe(bool readOnly1, bool readOnly2, bool held1, bool held2)
                        {
                            FileStream h1 = null, h2 = null;
                            try
                            {
                                File.SetAttributes(lock1, readOnly1 ? FileAttributes.ReadOnly : FileAttributes.Normal);
                                File.SetAttributes(lock2, readOnly2 ? FileAttributes.ReadOnly : FileAttributes.Normal);
                                if (held1) h1 = new FileStream(lock1, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                                if (held2) h2 = new FileStream(lock2, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                                string slotFault;
                                return Program.TryProbeDataRootWritable(slotRoot, out slotFault) ? "writable" : "refused: " + slotFault;
                            }
                            finally
                            {
                                if (h1 != null) h1.Dispose();
                                if (h2 != null) h2.Dispose();
                                File.SetAttributes(lock1, FileAttributes.Normal);
                                File.SetAttributes(lock2, FileAttributes.Normal);
                            }
                        }
                        string bothReadOnly = SlotProbe(true, true, false, false);
                        string secondReadOnly = SlotProbe(false, true, true, false);
                        string firstReadOnly = SlotProbe(true, false, false, true);
                        Check("instance slots: a read-only slot lock file is reported as an unwritable data folder, never as a running instance (both: " +
                              bothReadOnly + "; slot 1 held, slot 2 read-only: " + secondReadOnly + "; slot 2 held, slot 1 read-only: " + firstReadOnly + ")",
                            bothReadOnly.StartsWith("refused: ", StringComparison.Ordinal) && bothReadOnly.Contains(".instance-slot-1.lock") &&
                            secondReadOnly.StartsWith("refused: ", StringComparison.Ordinal) && secondReadOnly.Contains(".instance-slot-2.lock") &&
                            firstReadOnly.StartsWith("refused: ", StringComparison.Ordinal) && firstReadOnly.Contains(".instance-slot-1.lock"));
                        string bothHeld = SlotProbe(false, false, true, true);
                        string bothFree = SlotProbe(false, false, false, false);
                        Check("instance slots: WITNESS two held slots and two free ones still probe writable, so two live instances keep the running message (" +
                              bothHeld + ", " + bothFree + ")",
                            bothHeld == "writable" && bothFree == "writable");
                    }
                    finally
                    {
                        if (slotRoot != null)
                        {
                            string slotRelease;
                            if (!Plugins.SelfTestScratch.TryRelease(slotRoot, out slotRelease))
                                sb.AppendLine("NOTE: instance-slot scratch left for the next sweep (" + slotRelease + ")");
                        }
                    }
                }

                // F-B21 (marathon 2026-12-01): an open Preferences footer kept a withdrawn update offer. A successful check
                // that found the running version current, or a catalog rolled back to an older one, clears the cached offer and
                // answers false, and the refresh returned on that false before repainting, so the link and its hand cursor
                // stayed while its click, which rereads the cache, did nothing. The refresh's seam runs here on a bare
                // TextBlock with a fake check: no request, no window.
                {
                    Func<string, bool, string, System.Windows.Controls.TextBlock> refreshed = delegate (string cachedBefore, bool answer, string cachedAfter)
                    {
                        var stamp = new System.Windows.Controls.TextBlock();
                        Wpf.OptionsWindow.ApplyRefreshedStamp(stamp, "2.0", cachedBefore);
                        System.Threading.Tasks.Task refresh = Wpf.OptionsWindow.RefreshUpdateStampCoreAsync(stamp, "2.0",
                            () => System.Threading.Tasks.Task.FromResult(answer), () => cachedAfter);
                        return refresh.IsCompleted && !refresh.IsFaulted ? stamp : null;
                    };
                    Func<System.Windows.Controls.TextBlock, bool> isLink = delegate (System.Windows.Controls.TextBlock stamp)
                    {
                        return stamp != null && stamp.Cursor == System.Windows.Input.Cursors.Hand && stamp.ToolTip != null;
                    };
                    // A current or an older catalog answer both leave the cache cleared ("") and answer false (AppUpdateCheck).
                    // The text SHOWN, read from the stamp's content: TextBlock.Text does not follow the link's inlines (F-A40).
                    Func<System.Windows.Controls.TextBlock, string> shown = Wpf.OptionsWindow.StampText;
                    var withdrawn = refreshed("2.1", false, "");
                    Check("update footer: a successful answer that withdraws the offer repaints the open footer as the plain version (" +
                          (withdrawn == null ? "refresh did not complete" : "'" + shown(withdrawn) + "', link " + isLink(withdrawn)) + ")",
                        withdrawn != null && shown(withdrawn) == AppUpdateCheck.FooterText("2.0", "") && !isLink(withdrawn));
                    var failed = refreshed("2.1", false, "2.1");
                    var newer = refreshed("2.1", true, "2.2");
                    Check("update footer: WITNESS a failed read keeps the cached offer's link and a newer release replaces it",
                        failed != null && shown(failed) == AppUpdateCheck.FooterText("2.0", "2.1") && isLink(failed) &&
                        newer != null && shown(newer) == AppUpdateCheck.FooterText("2.0", "2.2") && isLink(newer));
                }

                // F-A40 (marathon 2026-12-01): the footer's update link was the version TextBlock restyled, with a mouse-up handler
                // as its only gesture: not focusable, an automation peer of type Text with no Invoke, so the one place an app
                // update is offered could not be reached by keyboard or invoked by assistive technology. It is a Hyperlink inside
                // the stamp now. Built on bare TextBlocks in memory: no window, and nothing is clicked or invoked (the click opens
                // the releases page in a browser).
                {
                    Func<System.Windows.Controls.TextBlock, System.Windows.Documents.Hyperlink> linkOf = delegate (System.Windows.Controls.TextBlock stamp)
                    {
                        foreach (System.Windows.Documents.Inline inline in stamp.Inlines)
                        {
                            var found = inline as System.Windows.Documents.Hyperlink;
                            if (found != null) return found;
                        }
                        return null;
                    };
                    var offered = new System.Windows.Controls.TextBlock();
                    Wpf.OptionsWindow.ApplyRefreshedStamp(offered, "2.0", "2.1");
                    System.Windows.Documents.Hyperlink link = linkOf(offered);
                    System.Windows.Automation.Peers.AutomationPeer peer = link == null ? null
                        : System.Windows.Automation.Peers.ContentElementAutomationPeer.CreatePeerForElement(link);
                    bool invokable = peer != null && peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke) != null;
                    string peerName = peer == null ? "" : (peer.GetName() ?? "");
                    string peerType = peer == null ? "-" : peer.GetAutomationControlType().ToString();
                    Check("update footer: an offered update is a focusable Hyperlink that UI Automation can invoke (link " + (link != null) +
                          ", focusable " + (link != null && link.Focusable) + ", invoke " + invokable + ", type " + peerType +
                          ", name '" + peerName + "')",
                        link != null && link.Focusable && invokable && peerType == "Hyperlink" &&
                        peerName.IndexOf("2.1", StringComparison.Ordinal) >= 0);
                    Wpf.OptionsWindow.ApplyRefreshedStamp(offered, "2.0", "2.2");
                    System.Windows.Documents.Hyperlink repainted = linkOf(offered);
                    var hint = new System.Windows.Controls.TextBlock();
                    Wpf.OptionsWindow.ApplyRefreshedStamp(hint, "2.0", "");
                    Check("update footer: WITNESS a newer offer repaints the same link (one click handler, F373) and the plain version has no link ('" +
                          Wpf.OptionsWindow.StampText(offered) + "', '" + Wpf.OptionsWindow.StampText(hint) + "')",
                        ReferenceEquals(link, repainted) &&
                        Wpf.OptionsWindow.StampText(offered) == AppUpdateCheck.FooterText("2.0", "2.2") &&
                        linkOf(hint) == null && Wpf.OptionsWindow.StampText(hint) == AppUpdateCheck.FooterText("2.0", ""));
                }

                // F-A39 (marathon 2026-12-01): the pet catalog marked a folder's id seen before checking for its animations.xml,
                // so an empty bundled folder hid the library's complete copy of the same id. Scratch roots under TEMP.
                {
                    string catalogRoots = Path.Combine(Path.GetTempPath(), "dp-fa39-selftest-" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        string bundled = Path.Combine(catalogRoots, "bundled"), library = Path.Combine(catalogRoots, "library");
                        Directory.CreateDirectory(Path.Combine(bundled, "alpha"));
                        Directory.CreateDirectory(Path.Combine(library, "alpha"));
                        Directory.CreateDirectory(Path.Combine(bundled, "bravo"));
                        File.WriteAllText(Path.Combine(library, "alpha", "animations.xml"),
                            "<?xml version=\"1.0\"?><animations><header><petname>Alpha</petname></header></animations>");
                        var ids = CompanionCatalog.EnumerateIdsFrom(bundled, library);
                        Check("pet catalog: an incomplete bundled folder does not hide the library's complete copy of the same id ([" +
                              string.Join(",", ids.ToArray()) + "])", ids.Contains("alpha"));
                        Check("pet catalog: WITNESS a folder with no animations.xml in either root is still not listed",
                            !ids.Contains("bravo"));
                    }
                    finally { try { Directory.Delete(catalogRoots, true); } catch { } }
                }

                // F-A43 (marathon 2026-12-01): the module update rule compared System.Version values whose absent components
                // read -1, so an equal version spelt with one more part was an update for ever.
                {
                    var spelt = new RemoteCatalog();
                    spelt.Modules.Add(new CatalogModule { Id = "fourpart", Name = "Four Part", Version = "1.2.0.0" });
                    spelt.Modules.Add(new CatalogModule { Id = "threepart", Name = "Three Part", Version = "1.2.0" });
                    spelt.Modules.Add(new CatalogModule { Id = "revision", Name = "Revision", Version = "1.2.0.1" });
                    bool fourAsThree = Plugins.ModuleUpdateScan.FindUpdate(spelt, "fourpart", "1.2.0") != null;
                    bool threeAsTwo = Plugins.ModuleUpdateScan.FindUpdate(spelt, "threepart", "1.2") != null;
                    Check("module updates: an equal version spelt with more components is not an update (1.2.0 vs 1.2.0.0 offered " +
                          fourAsThree + ", 1.2 vs 1.2.0 offered " + threeAsTwo + ")",
                        !fourAsThree && !threeAsTwo);
                    Check("module updates: WITNESS a real fourth-component update and a real minor update are still offered",
                        Plugins.ModuleUpdateScan.FindUpdate(spelt, "revision", "1.2.0") != null &&
                        Plugins.ModuleUpdateScan.FindUpdate(spelt, "threepart", "1.1.9") != null);
                }

                // F-A38 (marathon 2026-12-01): one module's metadata getter that throws after admission aborted the weekly
                // update scan for every module, and hid the next module's live info from the Modules pane. Fake modules only.
                {
                    var healthyCatalog = new RemoteCatalog();
                    healthyCatalog.Modules.Add(new CatalogModule { Id = "healthy", Name = "Healthy", Version = "2.0.0" });
                    var healthy = new FixedInfoModule("healthy", "1.0.0");
                    var throwing = new ThrowingInfoModule();
                    Func<DesktopAICompanion.Modules.IModule[], string> scan = delegate (DesktopAICompanion.Modules.IModule[] loaded)
                    {
                        try { return Plugins.ModuleUpdateScan.Describe(Plugins.ModuleUpdateScan.FindUpdates(healthyCatalog, loaded, "99.0.0", null)); }
                        catch (Exception ex) { return "threw " + ex.GetType().Name; }
                    };
                    string throwingFirst = scan(new DesktopAICompanion.Modules.IModule[] { throwing, healthy });
                    string throwingLast = scan(new DesktopAICompanion.Modules.IModule[] { healthy, throwing });
                    Check("module updates: a module whose metadata getter throws costs only its own offer (first '" + throwingFirst +
                          "', last '" + throwingLast + "')",
                        throwingFirst == "Healthy 2.0.0" && throwingLast == "Healthy 2.0.0");
                    string folder = Wpf.ModulesPaneControl.LoadedFolderOf(healthy);
                    Func<DesktopAICompanion.Modules.IModule[], string> paneInfo = delegate (DesktopAICompanion.Modules.IModule[] loaded)
                    {
                        try
                        {
                            DesktopAICompanion.Modules.ModuleInfo info = Wpf.ModulesPaneControl.LoadedInfoIn(loaded, folder);
                            return info == null ? "none" : info.Id + " " + info.Version;
                        }
                        catch (Exception ex) { return "threw " + ex.GetType().Name; }
                    };
                    string paneThrowingFirst = paneInfo(new DesktopAICompanion.Modules.IModule[] { throwing, healthy });
                    Check("modules pane: a module whose metadata getter throws does not hide the next module's row ('" + paneThrowingFirst + "')",
                        paneThrowingFirst == "healthy 1.0.0");
                    Check("module updates: WITNESS the healthy module alone is offered its update and has its row",
                        scan(new DesktopAICompanion.Modules.IModule[] { healthy }) == "Healthy 2.0.0" &&
                        paneInfo(new DesktopAICompanion.Modules.IModule[] { healthy }) == "healthy 1.0.0");

                    // F-A38 rework (Codex A, the lead's rulings). The pane takes ONE snapshot per module: a located module
                    // whose getter answers once and then throws keeps its row, and the row's info is that first snapshot.
                    var onceLocated = new OnceThenThrowModule("onceid", "1.0.0");
                    Func<DesktopAICompanion.Modules.IModule, string> wanted = delegate (DesktopAICompanion.Modules.IModule m)
                    {
                        return ReferenceEquals(m, onceLocated) || ReferenceEquals(m, healthy) ? "wanted" : null;
                    };
                    string onceAnswer;
                    try
                    {
                        DesktopAICompanion.Modules.ModuleInfo got = Wpf.ModulesPaneControl.LoadedInfoIn(
                            new DesktopAICompanion.Modules.IModule[] { onceLocated }, "wanted", wanted);
                        onceAnswer = got == null ? "none" : (ReferenceEquals(got, onceLocated.FirstSnapshot) ? "first snapshot" : "another object");
                    }
                    catch (Exception ex) { onceAnswer = "threw " + ex.GetType().Name; }
                    Check("modules pane: a module whose getter answers once then throws keeps its row, from that one snapshot ('" +
                          onceAnswer + "', " + onceLocated.Reads + " read(s))",
                        onceAnswer == "first snapshot" && onceLocated.Reads == 1);
                    // A module with no load location (the documented fallback) ahead of a healthy one, whose getter answers an
                    // unrelated id once and then throws, does not hide the healthy row.
                    var onceLocationless = new OnceThenThrowModule("unrelated", "1.0.0");
                    string fallbackAnswer;
                    try
                    {
                        DesktopAICompanion.Modules.ModuleInfo got = Wpf.ModulesPaneControl.LoadedInfoIn(
                            new DesktopAICompanion.Modules.IModule[] { onceLocationless, healthy }, "wanted", wanted);
                        fallbackAnswer = got == null ? "none" : got.Id + " " + got.Version;
                    }
                    catch (Exception ex) { fallbackAnswer = "threw " + ex.GetType().Name; }
                    Check("modules pane: a locationless earlier module whose getter answers once then throws does not hide the healthy row ('" +
                          fallbackAnswer + "', " + onceLocationless.Reads + " read(s))",
                        fallbackAnswer == "healthy 1.0.0" && onceLocationless.Reads == 1);

                    // The weekly caller treats a throwing getter as an incomplete scan, as it treats a refused catalog entry:
                    // known offers are announced, the week is not stamped, and nothing says everything is current. Codex A's
                    // two scenarios: the healthy module current, and the healthy module with an update of its own.
                    var currentCatalog = new RemoteCatalog();
                    currentCatalog.Modules.Add(new CatalogModule { Id = "healthy", Name = "Healthy", Version = "1.0.0" });
                    Func<RemoteCatalog, string> weekly = delegate (RemoteCatalog weeklyCatalog)
                    {
                        try
                        {
                            int unreadable;
                            System.Collections.Generic.List<Plugins.ModuleUpdateOffer> found = Plugins.ModuleUpdateScan.FindUpdates(weeklyCatalog,
                                new DesktopAICompanion.Modules.IModule[] { new ThrowingInfoModule(), healthy }, "99.0.0",
                                new System.Collections.Generic.List<string>(), out unreadable);
                            string notStamped = StartUp.ModuleCheckNotStampedLine(0, unreadable);
                            string quiet = found.Count == 0 ? StartUp.ModuleCheckQuietLine(0, unreadable) : null;
                            return "offers '" + Plugins.ModuleUpdateScan.Describe(found) + "', " + (notStamped == null ? "stamped" : "not stamped") +
                                ", quiet '" + (quiet ?? "-") + "'";
                        }
                        catch (Exception ex) { return "threw " + ex.GetType().Name; }
                    };
                    string nothingNew = weekly(currentCatalog);
                    string oneNew = weekly(healthyCatalog);
                    Check("module updates: a throwing getter leaves the weekly check incomplete: known offers announced, not stamped, never everything current (" +
                          nothingNew + "; " + oneNew + ")",
                        nothingNew.StartsWith("offers '', not stamped", StringComparison.Ordinal) &&
                        nothingNew.IndexOf("everything is current", StringComparison.Ordinal) < 0 &&
                        oneNew == "offers 'Healthy 2.0.0', not stamped, quiet '-'");
                }

                // F-A42 (marathon 2026-12-01): the header name was found by a literal search for <petname>, so a commented-out
                // name won, a character reference stayed literal and a CDATA name came back as markup. Compared with XDocument
                // on the same strings, with plain and &amp; controls.
                {
                    string[] headerDocs =
                    {
                        "<animations><header><!-- <petname>Old</petname> --><petname>Atlas</petname></header></animations>",
                        "<animations><header><petname>R&#38;D</petname></header></animations>",
                        "<animations><header><petname><![CDATA[R&D]]></petname></header></animations>",
                        "<animations><header><petname>Atlas</petname></header></animations>",
                        "<animations><header><petname>R&amp;D</petname></header></animations>",
                    };
                    var headerMismatches = new StringBuilder();
                    foreach (string doc in headerDocs)
                    {
                        string fromCatalog = CompanionCatalog.HeaderNameFromText(doc);
                        System.Xml.Linq.XElement petElement = System.Xml.Linq.XDocument.Parse(doc).Root.Element("header").Element("petname");
                        string fromXml = petElement == null ? null : petElement.Value;
                        if (fromCatalog != fromXml) headerMismatches.Append("[" + (fromCatalog ?? "null") + " vs " + (fromXml ?? "null") + "] ");
                    }
                    Check("pet names: a header is read as XML: a commented-out name, a character reference and CDATA give what XDocument gives (" +
                          (headerMismatches.Length == 0 ? "all agree" : headerMismatches.ToString().Trim()) + ")",
                        headerMismatches.Length == 0);
                }

                // F-A42, Codex A's case from disk: the shipped default pet with a valid 34,000-character comment right inside
                // <header>, a literal </header> near its start. The file-backed read stopped at that raw </header> and found no
                // name. Scratch files under TEMP, removed after; the plain-comment copy is the control.
                {
                    string commentRoot = Path.Combine(Path.GetTempPath(), "dp-fa42-selftest-" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        Directory.CreateDirectory(commentRoot);
                        string shipped = Properties.Resources.animations;
                        int headerOpen = shipped.IndexOf("<header", StringComparison.Ordinal);
                        int insertAt = headerOpen < 0 ? -1 : shipped.IndexOf('>', headerOpen) + 1;
                        string bulk = new string('x', 34000 - "<!-- </header>  -->".Length);
                        string holdingPath = Path.Combine(commentRoot, "holding.xml"), plainPath = Path.Combine(commentRoot, "plain.xml");
                        File.WriteAllText(holdingPath, shipped.Insert(insertAt, "<!-- </header> " + bulk + " -->"), new UTF8Encoding(false));
                        File.WriteAllText(plainPath, shipped.Insert(insertAt, "<!-- " + bulk + " -->"), new UTF8Encoding(false));
                        // By local name: the shipped document declares a default namespace.
                        System.Xml.Linq.XElement shippedHeader = null, shippedPet = null;
                        foreach (System.Xml.Linq.XElement e in System.Xml.Linq.XDocument.Load(holdingPath).Root.Elements())
                            if (e.Name.LocalName == "header") { shippedHeader = e; break; }
                        if (shippedHeader != null)
                            foreach (System.Xml.Linq.XElement e in shippedHeader.Elements())
                                if (e.Name.LocalName == "petname") { shippedPet = e; break; }
                        string expected = shippedPet == null ? null : shippedPet.Value;
                        string fromHolding = CompanionCatalog.ReadHeaderName(holdingPath);
                        string fromPlain = CompanionCatalog.ReadHeaderName(plainPath);
                        Check("pet names: from disk, a comment in the header holding </header> does not cut the header short ('" +
                              (fromHolding ?? "null") + "', plain '" + (fromPlain ?? "null") + "', XDocument '" + (expected ?? "null") + "')",
                            expected != null && fromHolding == expected && fromPlain == expected);
                        // Codex A's second case: a valid 771,000-character comment IMMEDIATELY after the complete </petname>,
                        // past the read bound. A reader that moves past </petname> before keeping its text skips into that
                        // comment, runs out at the bound and gives the title instead.
                        int petClose = shipped.IndexOf("</petname>", StringComparison.Ordinal);
                        string afterPath = Path.Combine(commentRoot, "after-petname.xml");
                        File.WriteAllText(afterPath, shipped.Insert(petClose + "</petname>".Length, "<!--" + new string('x', 771000) + "-->"),
                            new UTF8Encoding(false));
                        string fromAfter = CompanionCatalog.ReadHeaderName(afterPath);
                        Check("pet names: from disk, a long comment right after </petname> does not lose the petname to the title ('" +
                              (fromAfter ?? "null") + "', XDocument '" + (expected ?? "null") + "')",
                            petClose > 0 && expected != null && fromAfter == expected);
                    }
                    finally { try { Directory.Delete(commentRoot, true); } catch { } }
                }

                // F-A36 (marathon 2026-12-01): a catalog request that began before a refresh (or a plain invalidation) and
                // answered after it published its older bytes with a fresh stamp, so the next pane read them warm. Codex A's
                // four no-network cases, on fake transports that answer when told; bytes compared by reference, nothing parsed.
                {
                    var pending = new System.Collections.Generic.List<System.Threading.Tasks.TaskCompletionSource<byte[]>>();
                    Func<bool, System.Threading.CancellationToken, System.Threading.Tasks.Task<byte[]>> transport =
                        delegate (bool proxy, System.Threading.CancellationToken token)
                        {
                            var request = new System.Threading.Tasks.TaskCompletionSource<byte[]>();
                            pending.Add(request);
                            return request.Task;
                        };
                    Func<System.Threading.Tasks.Task<byte[]>> fetch = delegate
                    {
                        return RemoteCatalogClient.FetchSharedBytesAsync(false, System.Threading.CancellationToken.None, transport);
                    };
                    byte[] v1 = { 1 }, v2 = { 2 }, v3 = { 3 }, v4 = { 4 };
                    Func<System.Threading.Tasks.Task<byte[]>, string> said = delegate (System.Threading.Tasks.Task<byte[]> t)
                    {
                        if (!t.IsCompleted) return "pending";
                        if (t.IsFaulted) return "failed";
                        byte[] b = t.Result;
                        return ReferenceEquals(b, v1) ? "v1" : ReferenceEquals(b, v2) ? "v2" : ReferenceEquals(b, v3) ? "v3" : ReferenceEquals(b, v4) ? "v4" : "?";
                    };
                    // Answer request i and wait for the fetch that made it to finish (its continuation may run on the pool).
                    Action<int, byte[], System.Threading.Tasks.Task<byte[]>> answer = delegate (int i, byte[] value, System.Threading.Tasks.Task<byte[]> waiter)
                    {
                        pending[i].SetResult(value);
                        try { waiter.Wait(5000); } catch (AggregateException) { }
                    };
                    Action<int, System.Threading.Tasks.Task<byte[]>> fail = delegate (int i, System.Threading.Tasks.Task<byte[]> waiter)
                    {
                        pending[i].SetException(new IOException("offline (hardening self-test fixture, F-A36)"));
                        try { waiter.Wait(5000); } catch (AggregateException) { }
                    };
                    try
                    {
                        // Control: an answer within its own generation is published, and the next read is warm.
                        RemoteCatalogClient.InvalidateShared(); pending.Clear();
                        var plainFetch = fetch(); answer(0, v1, plainFetch);
                        var plainNext = fetch();
                        string control = said(plainFetch) + "/" + said(plainNext) + "/" + pending.Count;

                        // 1: one refresh, then the old answer.
                        RemoteCatalogClient.InvalidateShared(); pending.Clear();
                        var old1 = fetch();
                        RemoteCatalogClient.InvalidateShared(); var refresh1 = fetch();
                        answer(1, v2, refresh1); answer(0, v1, old1);
                        var next1 = fetch();
                        string one = "next " + said(next1) + ", requests " + pending.Count;
                        control += "; " + said(old1) + "/" + said(refresh1);

                        // 2: two refreshes, then the old answer.
                        RemoteCatalogClient.InvalidateShared(); pending.Clear();
                        var old2 = fetch();
                        RemoteCatalogClient.InvalidateShared(); var refresh2a = fetch(); answer(1, v2, refresh2a);
                        RemoteCatalogClient.InvalidateShared(); var refresh2b = fetch(); answer(2, v3, refresh2b);
                        answer(0, v1, old2);
                        var next2 = fetch();
                        string two = "next " + said(next2) + ", requests " + pending.Count;

                        // 3: a plain invalidation, then the old answer.
                        RemoteCatalogClient.InvalidateShared(); pending.Clear();
                        var old3 = fetch();
                        RemoteCatalogClient.InvalidateShared();
                        answer(0, v1, old3);
                        var next3 = fetch();
                        if (pending.Count > 1) answer(1, v4, next3);
                        string three = "next " + said(next3) + ", requests " + pending.Count;

                        // 4: a refresh that fails, then the old answer.
                        RemoteCatalogClient.InvalidateShared(); pending.Clear();
                        var old4 = fetch();
                        RemoteCatalogClient.InvalidateShared(); var refresh4 = fetch();
                        fail(1, refresh4);
                        answer(0, v1, old4);
                        var next4 = fetch();
                        if (pending.Count > 2) answer(2, v4, next4);
                        string four = "next " + said(next4) + ", requests " + pending.Count + ", refresh " + said(refresh4);

                        Check("catalog cache: a late old answer after one refresh does not replace the refreshed copy (" + one + ")",
                            one == "next v2, requests 2");
                        Check("catalog cache: a late old answer after two refreshes does not replace the newest copy (" + two + ")",
                            two == "next v3, requests 3");
                        Check("catalog cache: a late old answer after a plain invalidation is not served warm (" + three + ")",
                            three == "next v4, requests 2");
                        Check("catalog cache: a late old answer after a failed refresh is not served warm (" + four + ")",
                            four == "next v4, requests 3, refresh failed");
                        Check("catalog cache: WITNESS an answer in its own generation is published and read warm, and every caller gets its own answer (" +
                              control + ")",
                            control == "v1/v1/1; v1/v2");
                    }
                    finally { RemoteCatalogClient.InvalidateShared(); }
                }

                // F-A33 (marathon 2026-12-01): the update and removal markers are rewritten by their launch consumers from a
                // snapshot taken before the swaps or removals, so a request another instance made meanwhile was erased, and an
                // Unmark made meanwhile was undone. Codex A's five cases on scratch roots. The other instance is a thread
                // started from inside the consumer's own callback and waited for there up to 2 s: without the marker lock it
                // finishes in that window and the rewrite erases it; with the lock it waits for the rewrite and is joined
                // after the consumer returns.
                {
                    string pendingRoot = Path.Combine(Path.GetTempPath(), "dp-fa33-selftest-" + Guid.NewGuid().ToString("N"));
                    var siblings = new System.Collections.Generic.List<System.Threading.Thread>();
                    var siblingErrors = new StringBuilder();
                    Action<Action> sibling = delegate (Action request)
                    {
                        var thread = new System.Threading.Thread(delegate ()
                        {
                            try { request(); }
                            catch (Exception ex) { lock (siblingErrors) siblingErrors.Append(ex.GetType().Name + ": " + ex.Message + " "); }
                        }) { IsBackground = true };
                        siblings.Add(thread);
                        thread.Start();
                        thread.Join(2000);
                    };
                    Action joinSiblings = delegate
                    {
                        foreach (System.Threading.Thread thread in siblings) thread.Join(30000);
                        siblings.Clear();
                    };
                    Func<string, string, string, string> install = delegate (string modules, string folder, string content)
                    {
                        string dir = Path.Combine(modules, folder);
                        Directory.CreateDirectory(dir);
                        File.WriteAllText(Path.Combine(dir, "Module.dll"), content);
                        return dir;
                    };
                    Func<string, string, string> installed = delegate (string modules, string folder)
                    {
                        string file = Path.Combine(modules, folder, "Module.dll");
                        return File.Exists(file) ? File.ReadAllText(file) : "(none)";
                    };
                    Func<string, string, string, string> stage = delegate (string staging, string id, string content)
                    {
                        string dir = Plugins.PendingModuleUpdates.PrepareStagingDirectory(id, staging);
                        File.WriteAllText(Path.Combine(dir, "Module.dll"), content);
                        return dir;
                    };
                    try
                    {
                        // Updates. 1: the same module queued again once its first swap has landed (Codex A's alpha-twice).
                        foreach (bool sameModule in new[] { true, false })
                        {
                            string root = Path.Combine(pendingRoot, sameModule ? "update-twice" : "update-bravo");
                            string modules = Path.Combine(root, "modules"), staging = Path.Combine(root, "staging");
                            string marker = Path.Combine(root, "pending-module-updates.txt");
                            install(modules, "alpha", "alpha v1");
                            install(modules, "bravo", "bravo v1");
                            stage(staging, "alpha", "alpha v2");
                            Plugins.PendingModuleUpdates.MarkForUpdate("alpha", marker);
                            string second = sameModule ? "alpha" : "bravo";
                            bool queued = false;
                            Plugins.PendingModuleUpdates.ProcessPending(modules, staging, marker, delegate (string line)
                            {
                                if (queued || !line.StartsWith("updated module 'alpha'", StringComparison.Ordinal)) return;
                                queued = true;
                                sibling(delegate
                                {
                                    stage(staging, second, second + (sameModule ? " v3" : " v2"));
                                    Plugins.PendingModuleUpdates.MarkForUpdate(second, marker);
                                });
                            });
                            joinSiblings();
                            bool stillStaged = Plugins.PendingModuleUpdates.IsStaged(second, marker, staging);
                            Plugins.PendingModuleUpdates.ProcessPending(modules, staging, marker, null);
                            string result = "queued " + queued + ", staged after the first launch " + stillStaged + ", " + second + " now '" +
                                installed(modules, second) + "'";
                            if (sameModule)
                                Check("module updates: the same module queued again while its first swap finishes is applied at the next launch (" + result + ")",
                                    queued && stillStaged && installed(modules, "alpha") == "alpha v3");
                            else
                                Check("module updates: another module queued while a swap runs is applied at the next launch (" + result + ")",
                                    queued && stillStaged && installed(modules, "bravo") == "bravo v2");
                        }

                        // Removals. bravo queued while alpha's removal completes; a new request for the same folder (a reinstalled
                        // alpha, new identity); and an Unmark made while the consumer runs (a successful update cancels the pending
                        // uninstall of a module whose removal failed this launch).
                        foreach (string removalCase in new[] { "other", "same-folder", "cancel" })
                        {
                            string root = Path.Combine(pendingRoot, "removal-" + removalCase);
                            string modules = Path.Combine(root, "modules"), staging = Path.Combine(root, "staging");
                            string data = Path.Combine(root, "data"), marker = Path.Combine(root, "pending-module-removals.txt");
                            Directory.CreateDirectory(data);
                            string alphaDir = install(modules, "alpha", "alpha v1");
                            install(modules, "bravo", "bravo v1");
                            Plugins.PendingModuleRemovals.MarkForRemoval("alpha", removalCase == "same-folder" ? "alpha-old" : "alpha", marker);
                            bool queued = false;
                            FileStream hold = removalCase == "cancel"
                                ? new FileStream(Path.Combine(alphaDir, "Module.dll"), FileMode.Open, FileAccess.Read, FileShare.None) : null;
                            try
                            {
                                Plugins.PendingModuleRemovals.ProcessPending(modules, marker, data, staging, delegate (string line)
                                {
                                    if (queued) return;
                                    if (removalCase == "cancel" ? line.StartsWith("alpha was not removed", StringComparison.Ordinal)
                                                                : line.StartsWith("removed pending-uninstalled module 'alpha'", StringComparison.Ordinal))
                                    {
                                        queued = true;
                                        sibling(delegate
                                        {
                                            if (removalCase == "other") Plugins.PendingModuleRemovals.MarkForRemoval("bravo", "next-id", marker);
                                            else if (removalCase == "same-folder")
                                            {
                                                install(modules, "alpha", "alpha reinstalled");
                                                Plugins.PendingModuleRemovals.MarkForRemoval("alpha", "next-id", marker);
                                            }
                                            else Plugins.PendingModuleRemovals.Unmark("alpha", marker);
                                        });
                                    }
                                }, new System.Collections.Generic.List<string>());
                            }
                            finally { if (hold != null) hold.Dispose(); }
                            joinSiblings();
                            bool alphaMarked = Plugins.PendingModuleRemovals.IsMarked("alpha", marker);
                            bool bravoMarked = Plugins.PendingModuleRemovals.IsMarked("bravo", marker);
                            Plugins.PendingModuleRemovals.ProcessPending(modules, marker, data, staging, null, new System.Collections.Generic.List<string>());
                            bool alphaThere = Directory.Exists(Path.Combine(modules, "alpha")), bravoThere = Directory.Exists(Path.Combine(modules, "bravo"));
                            string result = "queued " + queued + ", marked after the first launch alpha " + alphaMarked + " bravo " + bravoMarked +
                                ", after the second alpha " + (alphaThere ? "present" : "gone") + " bravo " + (bravoThere ? "present" : "gone");
                            if (removalCase == "other")
                                Check("module removals: an uninstall queued while another completes runs at the next launch (" + result + ")",
                                    queued && bravoMarked && !bravoThere);
                            else if (removalCase == "same-folder")
                                Check("module removals: a new uninstall of the same folder queued while the old one completes runs at the next launch (" + result + ")",
                                    queued && alphaMarked && !alphaThere);
                            else
                                Check("module removals: an Unmark made while the consumer runs is not undone by its rewrite (" + result + ")",
                                    queued && !alphaMarked && alphaThere);
                        }
                        Check("module markers: WITNESS no other-instance request failed (" + (siblingErrors.Length == 0 ? "none" : siblingErrors.ToString().Trim()) + ")",
                            siblingErrors.Length == 0);
                    }
                    finally
                    {
                        joinSiblings();
                        try { Directory.Delete(pendingRoot, true); } catch { }
                    }
                }

                // F-A57 rework (Codex A's control; the lead's ruling "no lease, no mutation"): markers in a writable folder whose
                // lease files are read-only. Each writer refuses with its could-not-be-locked message and leaves the marker as it
                // was; each launch consumer defers, says so naming the lease file, and changes nothing on disk. a1ce48dd wrote
                // and swapped without a lease here.
                {
                    string leaseRoot = Path.Combine(Path.GetTempPath(), "dp-fa57-selftest-" + Guid.NewGuid().ToString("N"));
                    var readOnlyLeases = new System.Collections.Generic.List<string>();
                    Func<string, string> readOnlyLease = delegate (string marker)
                    {
                        string lease = marker + ".lock";
                        File.WriteAllText(lease, "");
                        File.SetAttributes(lease, FileAttributes.ReadOnly);
                        readOnlyLeases.Add(lease);
                        return lease;
                    };
                    Func<Action, string> refusal = delegate (Action write)
                    {
                        try { write(); return "(written)"; }
                        catch (IOException ex) { return ex.Message; }
                    };
                    Func<string, string> lines = delegate (string marker)
                    {
                        return File.Exists(marker) ? string.Join(",", File.ReadAllLines(marker)) : "(none)";
                    };
                    try
                    {
                        string modules = Path.Combine(leaseRoot, "modules"), staging = Path.Combine(leaseRoot, "staging");
                        string data = Path.Combine(leaseRoot, "data");
                        Directory.CreateDirectory(data);
                        string alphaDir = Path.Combine(modules, "alpha");
                        Directory.CreateDirectory(alphaDir);
                        File.WriteAllText(Path.Combine(alphaDir, "Module.dll"), "alpha v1");
                        string stagedAlpha = Plugins.PendingModuleUpdates.PrepareStagingDirectory("alpha", staging);
                        File.WriteAllText(Path.Combine(stagedAlpha, "Module.dll"), "alpha v2");
                        string updates = Path.Combine(leaseRoot, "pending-module-updates.txt");
                        string removals = Path.Combine(leaseRoot, "pending-module-removals.txt");
                        File.WriteAllLines(updates, new[] { "alpha" });
                        File.WriteAllLines(removals, new[] { "alpha" });
                        string updateLease = readOnlyLease(updates), removalLease = readOnlyLease(removals);

                        string markRefusal = refusal(delegate { Plugins.PendingModuleUpdates.MarkForUpdate("bravo", updates); });
                        Check("module markers: an update mark with no lease to be had refuses and leaves the queue as it was (" + markRefusal +
                              "; queue " + lines(updates) + ")",
                            markRefusal.IndexOf("could not be locked", StringComparison.Ordinal) >= 0 &&
                            markRefusal.IndexOf(updateLease, StringComparison.OrdinalIgnoreCase) >= 0 && lines(updates) == "alpha");

                        string removalRefusal = refusal(delegate { Plugins.PendingModuleRemovals.MarkForRemoval("bravo", "bravo", removals); });
                        string unmarkRefusal = refusal(delegate { Plugins.PendingModuleRemovals.Unmark("alpha", removals); });
                        Check("module markers: a removal mark or an Unmark with no lease to be had refuses and leaves the marker as it was (" +
                              removalRefusal + "; " + unmarkRefusal + "; marker " + lines(removals) + ")",
                            removalRefusal.IndexOf("could not be locked", StringComparison.Ordinal) >= 0 &&
                            unmarkRefusal.IndexOf("could not be locked", StringComparison.Ordinal) >= 0 &&
                            removalRefusal.IndexOf(removalLease, StringComparison.OrdinalIgnoreCase) >= 0 && lines(removals) == "alpha");

                        string queueBefore = lines(updates);
                        var updateLaunch = new System.Collections.Generic.List<string>();
                        Plugins.PendingModuleUpdates.ProcessPending(modules, staging, updates, delegate (string line) { updateLaunch.Add(line); });
                        string alphaNow = File.ReadAllText(Path.Combine(alphaDir, "Module.dll"));
                        Check("module markers: a launch whose update-marker lease cannot be had defers the swap and names the lease file (" +
                              string.Join(" | ", updateLaunch.ToArray()) + "; alpha '" + alphaNow + "')",
                            updateLaunch.Count == 1 && updateLaunch[0].IndexOf("lock could not be taken", StringComparison.Ordinal) >= 0 &&
                            updateLaunch[0].IndexOf(updateLease, StringComparison.OrdinalIgnoreCase) >= 0 &&
                            alphaNow == "alpha v1" && Directory.Exists(stagedAlpha) && lines(updates) == queueBefore);

                        string removalsBefore = lines(removals);
                        var removalLaunch = new System.Collections.Generic.List<string>();
                        Plugins.PendingModuleRemovals.ProcessPending(modules, removals, data, staging, delegate (string line) { removalLaunch.Add(line); },
                            new System.Collections.Generic.List<string>());
                        Check("module markers: a launch whose removal-marker lease cannot be had defers the removal and names the lease file (" +
                              string.Join(" | ", removalLaunch.ToArray()) + "; alpha " + (Directory.Exists(alphaDir) ? "present" : "gone") + ")",
                            removalLaunch.Count == 1 && removalLaunch[0].IndexOf("lock could not be taken", StringComparison.Ordinal) >= 0 &&
                            removalLaunch[0].IndexOf(removalLease, StringComparison.OrdinalIgnoreCase) >= 0 &&
                            Directory.Exists(alphaDir) && lines(removals) == removalsBefore);

                        // Codex A's sharing case: the pre-lease readability probe must never refuse a writer that holds the lease.
                        // Its handle is held open across the real leased writes: MarkForUpdate's WriteAllLines, and the Delete an
                        // Unmark of the last line makes.
                        string sharedUpdates = Path.Combine(leaseRoot, "shared-updates.txt");
                        string sharedRemovals = Path.Combine(leaseRoot, "shared-removals.txt");
                        File.WriteAllLines(sharedUpdates, new[] { "alpha" });
                        File.WriteAllLines(sharedRemovals, new[] { "alpha" });
                        string writeUnderProbe, deleteUnderProbe;
                        using (FileStream updatesProbe = Plugins.PendingModuleUpdates.OpenMarkerProbe(sharedUpdates))
                        using (FileStream removalsProbe = Plugins.PendingModuleUpdates.OpenMarkerProbe(sharedRemovals))
                        {
                            writeUnderProbe = refusal(delegate { Plugins.PendingModuleUpdates.MarkForUpdate("bravo", sharedUpdates); });
                            deleteUnderProbe = refusal(delegate { Plugins.PendingModuleRemovals.Unmark("alpha", sharedRemovals); });
                        }
                        Check("module markers: a leased writer's write and delete succeed while the readability probe's handle is open (" +
                              writeUnderProbe + "; " + deleteUnderProbe + "; queue " + lines(sharedUpdates) + "; removal marker " + lines(sharedRemovals) + ")",
                            writeUnderProbe == "(written)" && deleteUnderProbe == "(written)" &&
                            lines(sharedUpdates) == "alpha,bravo" && lines(sharedRemovals) == "(none)");

                        // Codex A's other order: the probe while a writer holds the lease AND an open handle on the marker that
                        // shares read, write and delete. 58cdd7ed's ReadAllLines called such a marker unreadable on both launch
                        // paths. The probe must read it, and each launch must wait for the lease instead of giving up; the writer
                        // lets go after a pause and the launch then does its work.
                        string heldModules = Path.Combine(leaseRoot, "held-modules"), heldStaging = Path.Combine(leaseRoot, "held-staging");
                        string heldData = Path.Combine(leaseRoot, "held-data");
                        Directory.CreateDirectory(heldData);
                        string heldAlpha = Path.Combine(heldModules, "alpha");
                        Directory.CreateDirectory(heldAlpha);
                        File.WriteAllText(Path.Combine(heldAlpha, "Module.dll"), "alpha v1");
                        string heldStagedAlpha = Plugins.PendingModuleUpdates.PrepareStagingDirectory("alpha", heldStaging);
                        File.WriteAllText(Path.Combine(heldStagedAlpha, "Module.dll"), "alpha v2");
                        string heldUpdates = Path.Combine(leaseRoot, "held-updates.txt");
                        string heldRemovals = Path.Combine(leaseRoot, "held-removals.txt");
                        File.WriteAllLines(heldUpdates, new[] { "alpha" });
                        File.WriteAllLines(heldRemovals, new[] { "alpha" });
                        Func<string, string, Action, string> whileWriterHolds = delegate (string marker, string category, Action launch)
                        {
                            var holding = new System.Threading.ManualResetEventSlim(false);
                            string writerState = "(the writer never reported)";
                            var writer = new System.Threading.Thread(delegate ()
                            {
                                Plugins.MarkerLeaseCause cause;
                                string reason;
                                IDisposable lease = Plugins.MarkerLease.TryAcquire(category, marker, 2000, out cause, out reason);
                                if (lease == null) { writerState = "(the writer got no lease: " + cause + ", " + reason + ")"; holding.Set(); return; }
                                using (lease)
                                using (new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                                {
                                    writerState = "held";
                                    holding.Set();
                                    System.Threading.Thread.Sleep(1000);
                                }
                            });
                            writer.IsBackground = true;
                            writer.Start();
                            holding.Wait(5000);
                            string probe = writerState != "held" ? writerState
                                : Plugins.PendingModuleUpdates.MarkerReadable(marker) ? "probe readable" : "probe UNREADABLE";
                            var watch = System.Diagnostics.Stopwatch.StartNew();
                            launch();
                            long waited = watch.ElapsedMilliseconds;
                            writer.Join(15000);
                            return probe + ", launch took " + waited + " ms";
                        };
                        var heldUpdateLaunch = new System.Collections.Generic.List<string>();
                        string updateHeld = whileWriterHolds(heldUpdates, "ModuleUpdateMarker", delegate
                        {
                            Plugins.PendingModuleUpdates.ProcessPending(heldModules, heldStaging, heldUpdates,
                                delegate (string line) { heldUpdateLaunch.Add(line); });
                        });
                        string heldAlphaNow = File.ReadAllText(Path.Combine(heldAlpha, "Module.dll"));
                        var heldRemovalLaunch = new System.Collections.Generic.List<string>();
                        string removalHeld = whileWriterHolds(heldRemovals, "ModuleRemovalMarker", delegate
                        {
                            Plugins.PendingModuleRemovals.ProcessPending(heldModules, heldRemovals, heldData, heldStaging,
                                delegate (string line) { heldRemovalLaunch.Add(line); }, new System.Collections.Generic.List<string>());
                        });
                        string heldUpdateLines = string.Join(" | ", heldUpdateLaunch.ToArray());
                        string heldRemovalLines = string.Join(" | ", heldRemovalLaunch.ToArray());
                        Check("module markers: the readability probe and both launches read a marker while a leased writer holds an open handle on it (" +
                              "update: " + updateHeld + "; " + heldUpdateLines + "; alpha '" + heldAlphaNow + "'; removal: " + removalHeld + "; " +
                              heldRemovalLines + "; alpha " + (Directory.Exists(heldAlpha) ? "present" : "gone") + ")",
                            updateHeld.StartsWith("probe readable,", StringComparison.Ordinal) &&
                            removalHeld.StartsWith("probe readable,", StringComparison.Ordinal) &&
                            heldUpdateLines.IndexOf("could not be read", StringComparison.Ordinal) < 0 &&
                            heldRemovalLines.IndexOf("could not be read", StringComparison.Ordinal) < 0 &&
                            heldAlphaNow == "alpha v2" && !Directory.Exists(heldAlpha));

                        // The Modules pane's queries, which stay outside the lease (the lead's follow-up to Codex A): IsMarked and
                        // IsStaged read through the same shared open, checked in both orders. While a leased writer holds the marker
                        // open they still answer from it, and a leased writer's write and delete go ahead while their handle is open
                        // (the seam runs the writer after the read, before the handle closes). 58cdd7ed read both with ReadAllLines.
                        string queryRemovals = Path.Combine(leaseRoot, "query-removals.txt");
                        string queryRemovalsLast = Path.Combine(leaseRoot, "query-removals-last.txt");
                        File.WriteAllLines(queryRemovals, new[] { "alpha" });
                        File.WriteAllLines(queryRemovalsLast, new[] { "alpha" });
                        bool markedWhileHeld = false, otherWhileHeld = true;
                        whileWriterHolds(queryRemovals, "ModuleRemovalMarker", delegate
                        {
                            markedWhileHeld = Plugins.PendingModuleRemovals.IsMarked("alpha", queryRemovals);
                            otherWhileHeld = Plugins.PendingModuleRemovals.IsMarked("bravo", queryRemovals);
                        });
                        string markUnderIsMarked = "(not run)", deleteUnderIsMarked = "(not run)";
                        bool markedAroundMark = Plugins.PendingModuleRemovals.IsMarked("alpha", queryRemovals, delegate
                        {
                            markUnderIsMarked = refusal(delegate { Plugins.PendingModuleRemovals.MarkForRemoval("bravo", "bravo", queryRemovals); });
                        });
                        bool bravoMarkedAfter = Plugins.PendingModuleRemovals.IsMarked("bravo", queryRemovals);
                        bool markedAroundDelete = Plugins.PendingModuleRemovals.IsMarked("alpha", queryRemovalsLast, delegate
                        {
                            deleteUnderIsMarked = refusal(delegate { Plugins.PendingModuleRemovals.Unmark("alpha", queryRemovalsLast); });
                        });
                        Check("module markers: IsMarked answers while a leased writer holds the removal marker open, and a leased writer's write and delete succeed while IsMarked's handle is open (" +
                              "held: alpha " + markedWhileHeld + ", bravo " + otherWhileHeld + "; under IsMarked: " + markUnderIsMarked +
                              ", bravo marked after " + bravoMarkedAfter + "; " + deleteUnderIsMarked + ", marker " + lines(queryRemovalsLast) + ")",
                            markedWhileHeld && !otherWhileHeld && markedAroundMark && markUnderIsMarked == "(written)" && bravoMarkedAfter &&
                            markedAroundDelete && deleteUnderIsMarked == "(written)" && lines(queryRemovalsLast) == "(none)");

                        string queryModules = Path.Combine(leaseRoot, "query-modules"), queryStaging = Path.Combine(leaseRoot, "query-staging");
                        string queryAlpha = Path.Combine(queryModules, "alpha");
                        Directory.CreateDirectory(queryAlpha);
                        File.WriteAllText(Path.Combine(queryAlpha, "Module.dll"), "alpha v1");
                        string queryStagedAlpha = Plugins.PendingModuleUpdates.PrepareStagingDirectory("alpha", queryStaging);
                        File.WriteAllText(Path.Combine(queryStagedAlpha, "Module.dll"), "alpha v2");
                        string queryUpdates = Path.Combine(leaseRoot, "query-updates.txt");
                        string queryUpdatesLast = Path.Combine(leaseRoot, "query-updates-last.txt");
                        File.WriteAllLines(queryUpdates, new[] { "alpha" });
                        File.WriteAllLines(queryUpdatesLast, new[] { "alpha" });
                        bool stagedWhileHeld = false;
                        whileWriterHolds(queryUpdates, "ModuleUpdateMarker", delegate
                        {
                            stagedWhileHeld = Plugins.PendingModuleUpdates.IsStaged("alpha", queryUpdates, queryStaging);
                        });
                        string writeUnderIsStaged = "(not run)";
                        bool stagedAroundWrite = Plugins.PendingModuleUpdates.IsStaged("alpha", queryUpdates, queryStaging, delegate
                        {
                            writeUnderIsStaged = refusal(delegate { Plugins.PendingModuleUpdates.MarkForUpdate("bravo", queryUpdates); });
                        });
                        // The update marker's leased delete is the launch's, once every marked swap is done. Its IsStaged answer is
                        // not asserted: the seam runs after the read and before the payload check, and the launch it runs has just
                        // swapped the payload away.
                        var launchUnderIsStaged = new System.Collections.Generic.List<string>();
                        Plugins.PendingModuleUpdates.IsStaged("alpha", queryUpdatesLast, queryStaging, delegate
                        {
                            Plugins.PendingModuleUpdates.ProcessPending(queryModules, queryStaging, queryUpdatesLast,
                                delegate (string line) { launchUnderIsStaged.Add(line); });
                        });
                        string queryAlphaNow = File.ReadAllText(Path.Combine(queryAlpha, "Module.dll"));
                        Check("module markers: IsStaged answers while a leased writer holds the update marker open, and a leased writer's write and delete succeed while IsStaged's handle is open (" +
                              "held: " + stagedWhileHeld + "; under IsStaged: " + writeUnderIsStaged + ", queue " + lines(queryUpdates) +
                              "; launch: " + string.Join(" | ", launchUnderIsStaged.ToArray()) + ", marker " + lines(queryUpdatesLast) +
                              ", alpha '" + queryAlphaNow + "')",
                            stagedWhileHeld && stagedAroundWrite && writeUnderIsStaged == "(written)" && lines(queryUpdates) == "alpha,bravo" &&
                            launchUnderIsStaged.Count > 0 && lines(queryUpdatesLast) == "(none)" && queryAlphaNow == "alpha v2");
                    }
                    finally
                    {
                        foreach (string lease in readOnlyLeases) { try { File.SetAttributes(lease, FileAttributes.Normal); } catch { } }
                        try { Directory.Delete(leaseRoot, true); } catch { }
                    }
                }

                // F-A41 (marathon 2026-12-01): a header read that failed (a transient hold) was cached as "no name", by path
                // under the file's unchanged length and write time, and by id until Forget or a restart. Scratch root under
                // TEMP; the id is Forgotten afterwards.
                {
                    string headerRoot = Path.Combine(Path.GetTempPath(), "dp-fa41-selftest-" + Guid.NewGuid().ToString("N"));
                    string petId = "dp_fa41_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                    try
                    {
                        string petDir = Path.Combine(headerRoot, petId);
                        Directory.CreateDirectory(petDir);
                        string petXml = Path.Combine(petDir, "animations.xml");
                        File.WriteAllText(petXml, "<?xml version=\"1.0\"?><animations><header><petname>Atlas</petname></header></animations>");
                        string heldPath, heldId;
                        using (new FileStream(petXml, FileMode.Open, FileAccess.Read, FileShare.None))
                        {
                            heldPath = CompanionCatalog.ReadHeaderName(petXml);
                            heldId = CompanionCatalog.DisplayNameForId(petId, headerRoot, null);
                        }
                        string afterPath = CompanionCatalog.ReadHeaderName(petXml);
                        string afterId = CompanionCatalog.DisplayNameForId(petId, headerRoot, null);
                        Check("pet names: a header that could not be read is not cached, by path or by id (held: " + (heldPath ?? "null") +
                              ", '" + heldId + "'; released: " + (afterPath ?? "null") + ", '" + afterId + "')",
                            heldPath == null && afterPath == "Atlas" && afterId == "Atlas");
                    }
                    finally
                    {
                        CompanionCatalog.Forget(petId);
                        try { Directory.Delete(headerRoot, true); } catch { }
                    }
                }

                // F-A44 (marathon 2026-12-01): a weekly check that refused a catalog entry is incomplete, and it logged that
                // everything (or every pet) was current all the same.
                {
                    string moduleRefused = StartUp.ModuleCheckQuietLine(0, 1) ?? "(none)";
                    Check("update checks: a module check with a refused entry never says everything is current ('" + moduleRefused + "')",
                        moduleRefused.IndexOf("everything is current", StringComparison.Ordinal) < 0 && moduleRefused != "(none)");
                    string petRefused = StartUp.PetCheckLine(0, 1);
                    Check("update checks: a pet check with a refused entry never says every pet is current ('" + petRefused + "')",
                        petRefused.IndexOf("every installed pet is current", StringComparison.Ordinal) < 0 &&
                        petRefused.IndexOf("1 companion entry was refused", StringComparison.Ordinal) >= 0);
                    Check("update checks: WITNESS a complete check says everything is current, and found pets are counted",
                        StartUp.ModuleCheckQuietLine(0, 0) == "[module] update check: everything is current" &&
                        StartUp.ModuleCheckQuietLine(1, 0) == null &&
                        StartUp.PetCheckLine(0, 0) == "[pets] update check: every installed pet is current" &&
                        StartUp.PetCheckLine(2, 0) == "[pets] update check: 2 pet(s) have a newer version");
                }

                // F-B22 (marathon 2026-12-01): the tray presence schedule's last line. A positive repair count won before the
                // final reading was asked whether it was known, so an INCONCLUSIVE last reading after one or three re-adds was
                // logged "recovered", which told the operator the icon was back when nothing said so. The verdict is given the
                // final reading and the repair count only, so it speaks of the final check, never of a history it does not
                // have (Codex A's tick fixture: nine present readings, then one inconclusive final check, no repair). Each
                // schedule below is folded the way PresenceTimer_Tick folds it: a re-add for every definite absence among the
                // nine tick readings (ShouldRepair), then the separate final reading.
                {
                    Func<bool?[], bool?, string> scheduleVerdict = delegate (bool?[] ticks, bool? final)
                    {
                        int repairs = 0;
                        foreach (bool? reading in ticks) if (TrayIconPresence.ShouldRepair(reading)) repairs++;
                        bool isError;
                        string line = TrayIconPresence.FinalVerdict(final, repairs, out isError);
                        return (isError ? "error " : "info ") + (line ?? "(none)");
                    };
                    bool?[] ninePresent = { true, true, true, true, true, true, true, true, true };
                    bool?[] oneRepair = { false, true, true, true, true, true, true, true, true };
                    bool?[] threeRepairs = { false, false, false, true, true, true, true, true, true };
                    bool?[] noneKnown = { null, null, null, null, null, null, null, null, null };
                    string ninePresentThenInconclusive = scheduleVerdict(ninePresent, null);
                    string oneRepairThenInconclusive = scheduleVerdict(oneRepair, null);
                    string threeRepairsThenInconclusive = scheduleVerdict(threeRepairs, null);
                    Check("tray presence: a final inconclusive check is said as inconclusive, never as recovered or as unknown throughout (" +
                          ninePresentThenInconclusive + "; " + oneRepairThenInconclusive + "; " + threeRepairsThenInconclusive + ")",
                        ninePresentThenInconclusive == "info final tray icon presence check was inconclusive" &&
                        oneRepairThenInconclusive == "info final tray icon presence check was inconclusive after 1 repair attempt(s)" &&
                        threeRepairsThenInconclusive == "info final tray icon presence check was inconclusive after 3 repair attempt(s)" &&
                        scheduleVerdict(noneKnown, null) == "info final tray icon presence check was inconclusive");
                    Check("tray presence: WITNESS a final absence is an error, a final presence after repairs is recovery, and a healthy run logs nothing",
                        scheduleVerdict(ninePresent, false) == "error tray icon STILL missing after 0 repair attempt(s); the shell is refusing it" &&
                        scheduleVerdict(threeRepairs, false) == "error tray icon STILL missing after 3 repair attempt(s); the shell is refusing it" &&
                        scheduleVerdict(oneRepair, true) == "info tray icon recovered after 1 repair attempt(s)" &&
                        scheduleVerdict(threeRepairs, true) == "info tray icon recovered after 3 repair attempt(s)" &&
                        scheduleVerdict(ninePresent, true) == "info (none)");
                }

                // WINDOW_BOTTOM is 0x80 and so falls OUTSIDE the 0x7F that NONE happens to equal. That makes
                // the NONE short-circuit in Eligible load-bearing rather than defensive: without it an
                // unconditional edge would be the one kind that stopped firing under a window.
                TNextAnimation.TOnly under = TNextAnimation.TOnly.WINDOW | TNextAnimation.TOnly.WINDOW_BOTTOM;
                Check("hang: an unconditional edge is still taken under a window",
                    TNextAnimation.Eligible(TNextAnimation.TOnly.NONE, under));
                Check("hang: the generic window edge still fires under a window",
                    TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW, under));
                Check("hang: a bottom-edge animation fires under a window only",
                    TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_BOTTOM, under) &&
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_BOTTOM, onTop) &&
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_BOTTOM, onLeft) &&
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_BOTTOM, TNextAnimation.TOnly.HORIZONTAL));
                Check("hang: the other window edges do not fire under a window",
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_TOP, under) &&
                    !TNextAnimation.Eligible(TNextAnimation.TOnly.WINDOW_LEFT, under));
                Check("hang: the only= vocabulary and the validator agree on window-bottom",
                    Xml.ParseOnlyFlag("window-bottom") == TNextAnimation.TOnly.WINDOW_BOTTOM &&
                    CompanionXmlValidator.IsAllowedOnly("window-bottom"));

                // Only an animation that can hang looks for an underside (N-audit-1106-225): the window walk runs only
                // when one of the current animation's border edges asks for exactly window-bottom with a weight above
                // zero, the one pick GripFor turns into a hang. Staged as a classic document's animations would be.
                {
                    var xGrip = new Xml(1);
                    var aGrip = new Animations(xGrip);
                    var hangs = new TAnimation("rise-and-hang", 1, xGrip);
                    hangs.EndBorder.Add(new TNextAnimation(2, 5, TNextAnimation.TOnly.WINDOW));
                    hangs.EndBorder.Add(new TNextAnimation(3, 5, TNextAnimation.TOnly.WINDOW_BOTTOM));
                    var wildcard = new TAnimation("rise", 2, xGrip);
                    wildcard.EndBorder.Add(new TNextAnimation(1, 5, TNextAnimation.TOnly.WINDOW));
                    wildcard.EndBorder.Add(new TNextAnimation(1, 5, TNextAnimation.TOnly.NONE));
                    var weightless = new TAnimation("rise-never-hangs", 3, xGrip);
                    weightless.EndBorder.Add(new TNextAnimation(1, 0, TNextAnimation.TOnly.WINDOW_BOTTOM));
                    aGrip.SheepAnimations[1] = hangs;
                    aGrip.SheepAnimations[2] = wildcard;
                    aGrip.SheepAnimations[3] = weightless;
                    Check("hang: WITNESS an animation with a window-bottom edge looks for an underside",
                        aGrip.HasUndersideGrip(1));
                    Check("hang: an animation whose border edges cannot hang does not look for an underside " +
                          "(window wildcard and unconditional " + aGrip.HasUndersideGrip(2) + ", weight-0 window-bottom " +
                          aGrip.HasUndersideGrip(3) + ", unknown animation " + aGrip.HasUndersideGrip(99) + ")",
                        !aGrip.HasUndersideGrip(2) && !aGrip.HasUndersideGrip(3) && !aGrip.HasUndersideGrip(99));

                    // N-bd-w7-host-1-02: the underside roll declines a pick that would not hang BEFORE it is announced or
                    // sounded. Each staged animation has one eligible edge, so each roll's winner is certain.
                    var wildcardOnly = new TAnimation("rise-wildcard-only", 4, xGrip);
                    wildcardOnly.EndBorder.Add(new TNextAnimation(2, 5, TNextAnimation.TOnly.WINDOW));
                    var bottomOnly = new TAnimation("rise-bottom-only", 5, xGrip);
                    bottomOnly.EndBorder.Add(new TNextAnimation(3, 5, TNextAnimation.TOnly.WINDOW_BOTTOM));
                    aGrip.SheepAnimations[4] = wildcardOnly;
                    aGrip.SheepAnimations[5] = bottomOnly;
                    aGrip.SheepSound[2] = new System.Collections.Generic.List<TSound> { new TSound { Probability = 100, Data = new byte[] { 1 } } };
                    aGrip.SheepSound[3] = new System.Collections.Generic.List<TSound> { new TSound { Probability = 100, Data = new byte[] { 2 } } };
                    var sounded = new System.Collections.Generic.List<int>();
                    Action<string, int, byte[], int> savedSink = Animations.SoundSink;
                    Animations.SoundSink = (pet, id, data, loop) => sounded.Add(id);
                    try
                    {
                        TNextAnimation.TOnly declinedOnly, hungOnly;
                        int declined = aGrip.SetNextBorderAnimation(4, under, out declinedOnly, true, FormCompanion.HangsFromUnderside);
                        Check("hang: a window-wildcard pick under a window, which would not hang, is declined before its sound plays (returned " +
                              declined + ", sounds sent " + sounded.Count + ")",
                            declined == -1 && declinedOnly == TNextAnimation.TOnly.WINDOW && sounded.Count == 0);
                        int hung = aGrip.SetNextBorderAnimation(5, under, out hungOnly, true, FormCompanion.HangsFromUnderside);
                        Check("hang: WITNESS a window-bottom pick under a window is played and its sound sent",
                            hung == 3 && hungOnly == TNextAnimation.TOnly.WINDOW_BOTTOM && sounded.Count == 1 && sounded[0] == 3);
                    }
                    finally { Animations.SoundSink = savedSink; }
                }

                // The rising-boundary test. Asymmetric with the descending one on purpose: landing rests ON
                // a surface, rising must pass THROUGH it.
                Check("hang: a rising step that passes the window's bottom edge is a hit",
                    DesktopGeometry.CrossesAscendingBoundary(520.0, -30.0, 500));
                Check("hang: a rising step that stops short is not",
                    !DesktopGeometry.CrossesAscendingBoundary(520.0, -10.0, 500));
                Check("hang: a pet already above the edge is not re-caught by it",
                    !DesktopGeometry.CrossesAscendingBoundary(480.0, -30.0, 500));
                Check("hang: a DOWNWARD step never catches an underside",
                    !DesktopGeometry.CrossesAscendingBoundary(480.0, 30.0, 500) &&
                    !DesktopGeometry.CrossesAscendingBoundary(520.0, 30.0, 500));
                Check("hang: a stationary pet never catches an underside",
                    !DesktopGeometry.CrossesAscendingBoundary(520.0, 0.0, 500));
                Check("hang: nonsense movement is rejected rather than propagated",
                    !DesktopGeometry.CrossesAscendingBoundary(double.NaN, -30.0, 500) &&
                    !DesktopGeometry.CrossesAscendingBoundary(520.0, double.NegativeInfinity, 500));

                // ---- module settings: a stored integer reads back in every culture (F-A18) ----
                // The in-tree writers store a module's integer setting in the invariant culture: the options pane for every
                // Int field (from host 1.14.0, which also stopped it storing some typed text raw; --wpf-options-selftest's
                // "bounds:" checks), ModuleKit's SpeechStyleSettings and AgentBroker's BrokerSettings. So the host's GetInt
                // parses with it too. It parsed with the current culture until host 1.14.0, which in ar-EG, fa-IR and he-IL
                // rejects the ASCII -7 those writers store; the two parses differ only in their sign symbols. WITNESS first:
                // the current culture does reject it in at least one of the five, so the culture axis is live. A scratch
                // settings.json, released afterwards.
                string intScratch = Plugins.SelfTestScratch.Create("hardening-settings-int");
                System.Globalization.CultureInfo intStartCulture = System.Globalization.CultureInfo.CurrentCulture;
                try
                {
                    string stored = (-7).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    string intPath = Path.Combine(intScratch, "settings.json");
                    File.WriteAllText(intPath, @"{""n"":""" + stored + @"""}");
                    string[] intCultures = { "sv-SE", "fi-FI", "ar-EG", "fa-IR", "he-IL" };
                    var rejecting = new System.Collections.Generic.List<string>();
                    var misread = new System.Collections.Generic.List<string>();
                    foreach (string name in intCultures)
                    {
                        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(name);
                        int current;
                        if (!int.TryParse(stored, out current) || current != -7) rejecting.Add(name);
                        int read = new Plugins.CompanionHost.ModuleSettings(intPath).GetInt("n", 999);
                        if (read != -7) misread.Add(name + " read " + read.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    System.Globalization.CultureInfo.CurrentCulture = intStartCulture;
                    Check("settings: WITNESS the current culture rejects the invariant -7 in at least one of " +
                        string.Join(", ", intCultures) + " (it does in " + (rejecting.Count == 0 ? "none" : string.Join(", ", rejecting)) +
                        "), so the culture axis is live", rejecting.Count > 0);
                    Check("settings: the host's GetInt reads back the invariant -7 the in-tree writers store, under " + string.Join(", ", intCultures) +
                        (misread.Count == 0 ? "" : " (" + string.Join("; ", misread) + ")"), misread.Count == 0);
                }
                finally
                {
                    System.Globalization.CultureInfo.CurrentCulture = intStartCulture;
                    string intDetail;
                    if (!Plugins.SelfTestScratch.TryRelease(intScratch, out intDetail))
                        sb.AppendLine("NOTE: settings scratch left for the next sweep (" + intDetail + ")");
                }

                if (ok) sb.AppendLine("PASS: focused runtime hardening regression harness.");
            }
            catch (MissingMemberException ex)
            {
                // A reflected member the suite needs is gone or renamed (Require, N-deadcode-08): reported as a
                // FAILED ASSERTION naming the member, not as an abort, because "every member this suite reflects
                // on exists" is the suite's first precondition and a FAIL line is the verdict the gate and the
                // mutation ladder grade (an EXC-only run has no verdict under F405, which is how the first whole
                // run graded this very mutation BROKEN). Nothing after the lookup can run without it, so the
                // suite stops here, as it always did.
                ok = false;
                sb.AppendLine("FAIL: reflection: every member the suite reflects on exists (" + ex.Message + ")");
            }
            catch (Exception ex)
            {
                ok = false;
                Exception inner = ex; while (inner.InnerException != null) inner = inner.InnerException;
                sb.AppendLine("EXC: " + inner.GetType().Name + ": " + inner.Message);
            }

            if (dataRootRedirected)
            {
                try { Environment.SetEnvironmentVariable(AppPaths.DataRootOverrideEnvironmentVariable, previousDataRoot); } catch { }
                string releaseDetail;
                if (!Plugins.SelfTestScratch.TryRelease(dataRootScratch, out releaseDetail))
                    sb.AppendLine("NOTE: data-root scratch left for the next sweep (" + releaseDetail + ")");
            }

            sb.AppendLine(ok ? "RESULT=PASS" : "RESULT=FAIL");
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "dp-hardening-selftest.txt"), sb.ToString()); } catch { }
            // To stdout as well: Invoke-SelfTests.ps1 prints the FAIL/EXC lines of a red run from the redirected
            // stdout log, which for this flag held nothing, so CI showed the exit code and no line (F348).
            Console.Out.Write(sb.ToString());
            return ok;
        }

        /// <summary>
        /// A settings probe is three files, not one: AppSettingsStore writes <c>path.bak</c> on every replace
        /// and leaves a 0-byte <c>path.lock</c> lease behind (OpenOrCreate, no DeleteOnClose). Every probe that
        /// points a store at a %TEMP% file must remove all three, and the two probes in this file each learned
        /// that separately (354 files, then 304). One helper, so the next probe cannot repeat it. Best-effort,
        /// because a self-test that fails on tidy-up would be reporting a problem it just caused itself; the
        /// assertion that the files are gone lives beside the probe, where a regression is named.
        /// </summary>
        private static void DeleteSettingsProbe(string path)
        {
            foreach (string leftover in new[] { path, path + ".bak", path + ".lock" })
                try { if (File.Exists(leftover)) File.Delete(leftover); } catch (Exception) { }
        }

        /// <summary>
        /// The default companion runs its own file, not a copy of it saved in settings.json (lane
        /// feature/stale-pet-xml, N-stale-pet-xml-01). The owner's pink_sheep ran its 1.0.0 definition for three weeks
        /// after the companion file was fixed, because a launch read only the copy. Each outcome of Resolve but a
        /// throwing reader's catch runs here on fakes, then the two cases the lane exists for go through the REAL
        /// library (CompanionCatalog.TryReadPetXml under this run's isolated data root) and the REAL settings store,
        /// written and reopened, so the marker's plumbing through Merge and Clone is asserted where it lives.
        /// The launch's write goes through ActiveCompanionSource.Commit here as it does in the app, so the fix round's
        /// guards (the review of 73e8cc3) are held as behaviour: a copy replaced on its header name is in its side file
        /// before anything is saved, nothing is saved when the side file cannot be written, a side file holding other
        /// text is never overwritten, and the launch line and the persist-failure warning say only what is true.
        /// </summary>
        /// <summary>A loaded module whose metadata getter throws, as a third-party getter can after admission (F-A38).</summary>
        private sealed class ThrowingInfoModule : DesktopAICompanion.Modules.IModule
        {
            public DesktopAICompanion.Modules.ModuleInfo Info
            {
                get { throw new InvalidOperationException("metadata getter fails (hardening self-test fixture, F-A38)"); }
            }
            public void Init(DesktopAICompanion.Modules.IHost host) { }
            public void Shutdown() { }
        }

        /// <summary>A loaded module whose getter answers once and then throws, the same snapshot object on that one read
        /// (F-A38 rework, Codex A).</summary>
        private sealed class OnceThenThrowModule : DesktopAICompanion.Modules.IModule
        {
            public readonly DesktopAICompanion.Modules.ModuleInfo FirstSnapshot;
            public int Reads;
            public OnceThenThrowModule(string id, string version)
            {
                FirstSnapshot = new DesktopAICompanion.Modules.ModuleInfo { Id = id, Name = id, Version = version };
            }
            public DesktopAICompanion.Modules.ModuleInfo Info
            {
                get
                {
                    Reads++;
                    if (Reads > 1) throw new InvalidOperationException("metadata getter fails on its second read (hardening self-test fixture, F-A38)");
                    return FirstSnapshot;
                }
            }
            public void Init(DesktopAICompanion.Modules.IHost host) { }
            public void Shutdown() { }
        }

        /// <summary>A loaded module reporting a fixed id and version (F-A38).</summary>
        private sealed class FixedInfoModule : DesktopAICompanion.Modules.IModule
        {
            private readonly DesktopAICompanion.Modules.ModuleInfo _info;
            public FixedInfoModule(string id, string version)
            {
                _info = new DesktopAICompanion.Modules.ModuleInfo { Id = id, Name = id, Version = version };
            }
            public DesktopAICompanion.Modules.ModuleInfo Info { get { return _info; } }
            public void Init(DesktopAICompanion.Modules.IHost host) { }
            public void Shutdown() { }
        }

        // Exercise the startup decision without opening a dialog, acquiring real slots or writing a probe.
        private static void CheckStartupDataRoot(Action<string, bool> check)
        {
            const string path = "fixture-root", lookupFault = "C34 synthetic lookup failure", probeFault = "fixture lock is read-only";
            const string dataCaption = "Data folder not writable";
            void Exercise(string name, bool failLookup, bool haveSlot, bool writable,
                string expectedSteps, string expectedCaption, string expectedDetail)
            {
                var steps = new System.Collections.Generic.List<string>();
                string message = null, caption = null;
                MessageBoxIcon icon = MessageBoxIcon.None;
                using (var token = new MemoryStream())
                {
                    string Resolve()
                    {
                        steps.Add("resolve");
                        if (failLookup) throw new TypeInitializationException("FixturePaths", new IOException(lookupFault));
                        return path;
                    }
                    bool Probe(string root, out string fault)
                    {
                        steps.Add(root == path ? "probe" : "wrong root");
                        fault = writable ? null : probeFault;
                        return writable;
                    }
                    IDisposable lease = null;
                    try
                    {
                        lease = Program.OpenStartupSlot(Resolve,
                            root => { steps.Add(root == path ? "acquire" : "wrong root"); return haveSlot ? token : null; },
                            Probe, (text, title, kind) => { steps.Add("report"); message = text; caption = title; icon = kind; },
                            delegate { });
                    }
                    catch (TypeInitializationException ex) when (ex.InnerException is IOException && ex.InnerException.Message == lookupFault)
                    {
                        steps.Add("uncaught");
                    }
                    if (lease != null) steps.Add("continue");
                    bool expectedMessage = expectedCaption == null ? message == null :
                        message != null && message.Contains(expectedDetail) &&
                        (expectedCaption == dataCaption
                            ? icon == MessageBoxIcon.Error && message.Contains(AppPaths.DataRootOverrideEnvironmentVariable) &&
                              message.Contains(failLookup ? "(unresolvable)" : path)
                            : icon == MessageBoxIcon.Information);
                    check(name, string.Join(",", steps) == expectedSteps && caption == expectedCaption &&
                        expectedMessage && object.ReferenceEquals(lease, haveSlot ? token : null));
                }
            }
            Exercise("C34 first root lookup reports startup diagnostic", true, false, false,
                "resolve,report", dataCaption, "IOException: " + lookupFault);
            Exercise("C34 a normal launch acquires the resolved slot without probing", false, true, false,
                "resolve,acquire,continue", null, null);
            Exercise("C34 a refused slot reports the unwritable root and probe detail", false, false, false,
                "resolve,acquire,probe,report", dataCaption, probeFault);
            Exercise("C34 a writable refused slot reports the two-instance limit", false, false, true,
                "resolve,acquire,probe,report", "Information", "Only 2 instances are allowed.");
        }

        private static void CheckActiveCompanionSource(Action<string, bool> check, StringBuilder sb)
        {
            Func<string, string, string, string> pet = (petname, title, body) =>
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<animations><header><author>probe</author><title>" + title +
                "</title><petname>" + petname + "</petname></header>" + body + "</animations>";
            // The owner's shape: the copy is the companion's 1.0.0 definition, the file is the fix, same header.
            string stale = pet("Pearl", "gSheep Pink", "<animation id=\"173\">six border nexts</animation>");
            string fresh = pet("Pearl", "gSheep Pink", "<animation id=\"173\">seven, one only=taskbar</animation>");
            // A later file that also renamed its companion: only the declared marker can tie the copy to it.
            string renamed = pet("Pearl the Second", "gSheep Pink", "<animation id=\"173\">renamed</animation>");
            // Hand-made XML: one names another companion, one is an edit of this companion under its own name.
            string mine = pet("Mine", "My own sheep", "<animation id=\"1\">hand-made</animation>");
            string edited = pet("Pearl", "gSheep Pink", "<animation id=\"173\">edited by hand</animation>");
            string fromArgument = pet("Arg", "From localxml=", "<animation id=\"1\">argument</animation>");

            Func<string, ActiveCompanionSource.PackReader> fileIs = text =>
                delegate (string askedId, out string fileText, out string fileError)
                {
                    fileText = text;
                    fileError = text == null ? "no such companion file" : null;
                    return text != null;
                };
            ActiveCompanionSource.PackReader noFile = fileIs(null);
            const string id = "pink_sheep";

            ActiveCompanionSource.Choice replaced = ActiveCompanionSource.Resolve(null, id, stale, null, fileIs(fresh));
            check("stale-pet-xml: a settings copy older than its companion file, with no marker (1.5.0's), is replaced by the file",
                replaced.Kind == ActiveCompanionSource.Kind.CompanionFile && replaced.Xml == fresh &&
                replaced.ReplacedStaleCopy && replaced.Fallback == stale &&
                replaced.Source == ActiveCompanionSource.PackMarker(fresh));

            ActiveCompanionSource.Choice declared = ActiveCompanionSource.Resolve(
                null, id, stale, ActiveCompanionSource.PackMarker(stale), fileIs(renamed));
            check("stale-pet-xml: a settings copy declared a copy of the file is replaced once the file moves on, whatever its header says",
                declared.Kind == ActiveCompanionSource.Kind.CompanionFile && declared.Xml == renamed &&
                declared.ReplacedStaleCopy && declared.Source == ActiveCompanionSource.PackMarker(renamed));

            ActiveCompanionSource.Choice next = ActiveCompanionSource.Resolve(null, id, replaced.Xml, replaced.Source, fileIs(fresh));
            check("stale-pet-xml: the replacement is said once: the next launch finds the copy current",
                next.Kind == ActiveCompanionSource.Kind.CompanionFile && next.Xml == fresh && !next.ReplacedStaleCopy &&
                next.Fallback == null && next.Source == ActiveCompanionSource.PackMarker(fresh));

            ActiveCompanionSource.Choice kept = ActiveCompanionSource.Resolve(
                null, id, edited, ActiveCompanionSource.CustomMarker(edited), fileIs(fresh));
            check("stale-pet-xml: a companion XML loaded by hand (marked custom) is kept although the companion file differs",
                kept.Kind == ActiveCompanionSource.Kind.SettingsCopy && kept.Xml == edited && !kept.ReplacedStaleCopy &&
                kept.Source == ActiveCompanionSource.CustomMarker(edited));
            ActiveCompanionSource.Choice cost = ActiveCompanionSource.Resolve(null, id, edited, null, fileIs(fresh));
            check("WITNESS stale-pet-xml: the same hand-edited copy with no marker (1.5.0's) is replaced, the cost that remains, and is to be kept aside first",
                cost.Kind == ActiveCompanionSource.Kind.CompanionFile && cost.Xml == fresh && cost.ReplacedStaleCopy &&
                cost.KeepReplacedCopy && cost.Fallback == edited);

            // A copy marked custom that is byte for byte the companion file is a copy of it: a 1.5.1 drop of the
            // companion's own file, which would otherwise be pinned as hand-loaded and never take the file's next update.
            ActiveCompanionSource.Choice droppedOwn = ActiveCompanionSource.Resolve(
                null, id, fresh, ActiveCompanionSource.CustomMarker(fresh), fileIs(fresh));
            check("stale-pet-xml: a copy marked custom that equals the companion file byte for byte is marked a copy of it",
                droppedOwn.Kind == ActiveCompanionSource.Kind.CompanionFile && droppedOwn.Xml == fresh &&
                !droppedOwn.ReplacedStaleCopy && droppedOwn.Source == ActiveCompanionSource.PackMarker(fresh));

            ActiveCompanionSource.Choice custom = ActiveCompanionSource.Resolve(null, "my-own-sheep", mine, null, noFile);
            check("stale-pet-xml: a custom XML with no companion file runs untouched",
                custom.Kind == ActiveCompanionSource.Kind.SettingsCopy && custom.Xml == mine &&
                !custom.ReplacedStaleCopy && custom.Fallback == null && custom.Source == "");

            ActiveCompanionSource.Choice other = ActiveCompanionSource.Resolve(null, id, mine, null, fileIs(fresh));
            check("stale-pet-xml: an undeclared copy that names a different companion is kept, and marked custom",
                other.Kind == ActiveCompanionSource.Kind.SettingsCopy && other.Xml == mine &&
                other.Source == ActiveCompanionSource.CustomMarker(mine));

            // A marker describes the text it was written for. One left beside a different xml (an older build changed
            // the xml and carried the key through) must not keep a stale copy: the copy is judged as unmarked.
            ActiveCompanionSource.Choice stray = ActiveCompanionSource.Resolve(
                null, id, stale, ActiveCompanionSource.CustomMarker(mine), fileIs(fresh));
            check("stale-pet-xml: a marker written for some other text is ignored, so it cannot keep a stale copy",
                stray.Kind == ActiveCompanionSource.Kind.CompanionFile && stray.Xml == fresh && stray.ReplacedStaleCopy);

            // Which replaced copies go to a side file first: those judged by their header name alone, which may be the
            // user's own XML. A declared copy of the file is a verbatim copy of an older file, so it is not.
            check("stale-pet-xml: a copy replaced on its header name alone is to be kept aside first, a declared copy of the file is not",
                replaced.KeepReplacedCopy && stray.KeepReplacedCopy && !declared.KeepReplacedCopy && !next.KeepReplacedCopy);

            ActiveCompanionSource.Choice argument = ActiveCompanionSource.Resolve(
                fromArgument, id, stale, ActiveCompanionSource.PackMarker(stale), fileIs(fresh));
            check("stale-pet-xml: localxml= comes first and is saved as a custom XML",
                argument.Kind == ActiveCompanionSource.Kind.LocalXmlArgument && argument.Xml == fromArgument &&
                argument.Source == ActiveCompanionSource.CustomMarker(fromArgument));

            ActiveCompanionSource.Choice firstLaunch = ActiveCompanionSource.Resolve(null, id, "", null, fileIs(fresh));
            ActiveCompanionSource.Choice equal = ActiveCompanionSource.Resolve(null, id, fresh, null, fileIs(fresh));
            check("stale-pet-xml: no copy, or a copy equal to the file, runs the file, marked a copy of it, with nothing replaced",
                firstLaunch.Kind == ActiveCompanionSource.Kind.CompanionFile && firstLaunch.Xml == fresh && !firstLaunch.ReplacedStaleCopy &&
                firstLaunch.Source == ActiveCompanionSource.PackMarker(fresh) &&
                equal.Kind == ActiveCompanionSource.Kind.CompanionFile && equal.Xml == fresh && !equal.ReplacedStaleCopy &&
                equal.Source == ActiveCompanionSource.PackMarker(fresh));

            ActiveCompanionSource.Choice nothing = ActiveCompanionSource.Resolve(null, id, "", null, noFile);
            ActiveCompanionSource.Choice unreadable = ActiveCompanionSource.Resolve(
                null, id, stale, ActiveCompanionSource.PackMarker(stale), noFile);
            check("stale-pet-xml: with the companion file unreadable the copy keeps running, and with neither there is nothing to run",
                nothing.Kind == ActiveCompanionSource.Kind.None && nothing.Xml == null &&
                (nothing.Reason ?? "").IndexOf("no copy in settings", StringComparison.Ordinal) >= 0 &&
                unreadable.Kind == ActiveCompanionSource.Kind.SettingsCopy && unreadable.Xml == stale &&
                unreadable.Source == ActiveCompanionSource.PackMarker(stale));

            check("stale-pet-xml: two texts are one companion by the cards' header name, petname first, then the title less a legacy (converted)",
                ActiveCompanionSource.SameCompanion(pet("Pearl", "One", ""), pet("Pearl", "Two", "")) &&
                ActiveCompanionSource.SameCompanion("<header><title>Kuromi (converted)</title></header>",
                                                    "<header><title>Kuromi</title></header>") &&
                !ActiveCompanionSource.SameCompanion(mine, fresh) &&
                !ActiveCompanionSource.SameCompanion("<animations/>", "<animations/>"));

            // The launch line says what Resolve proved, that the copy DIFFERED from the file (never that it was older:
            // a hand edit, a namesake or a file that went backwards all differ too), and names the side file.
            string keptPath = Path.Combine("probe-dir", ActiveCompanionSource.KeptCopyFileName(stale));
            string line = ActiveCompanionSource.Describe(replaced, id, true, keptPath);
            check("stale-pet-xml: the launch line names the companion file, and says the copy in settings differed from it, was replaced and where it is kept",
                line.StartsWith("[companions] ", StringComparison.Ordinal) &&
                line.IndexOf("runs from its companion file", StringComparison.Ordinal) >= 0 &&
                line.IndexOf("the copy saved in settings differed from it and has been replaced", StringComparison.Ordinal) >= 0 &&
                line.IndexOf(keptPath, StringComparison.Ordinal) >= 0 &&
                line.IndexOf("an older version", StringComparison.Ordinal) < 0 &&
                ActiveCompanionSource.Describe(next, id, true, null).IndexOf("replaced", StringComparison.Ordinal) < 0 &&
                ActiveCompanionSource.Describe(custom, "my-own-sheep", true, null).IndexOf("runs from the copy saved in settings", StringComparison.Ordinal) >= 0);
            // ...and says it only once the write that replaced the copy succeeded.
            check("stale-pet-xml: the launch line claims no replacement when the write that would have made it failed",
                ActiveCompanionSource.Describe(replaced, id, false, null).IndexOf("replaced", StringComparison.Ordinal) < 0 &&
                ActiveCompanionSource.Describe(replaced, id, false, null).IndexOf("runs from its companion file", StringComparison.Ordinal) >= 0);

            // A refused save of the companion file's text leaves the copy in settings, so the next launch resolves to the
            // file again: the warning says that, not 1.5.0's "the previous pet will return", which is false here.
            int refusedSaves = 0;
            string refusedKeptAt;
            string refusedWarning;
            bool refusedSaved = ActiveCompanionSource.Commit(next, id, (x, s) => { refusedSaves++; return false; }, null,
                                                             out refusedKeptAt, out refusedWarning);
            check("stale-pet-xml: a refused save of the companion file says it runs from that file again at the next launch, not that the previous pet returns",
                !refusedSaved && refusedSaves == 1 && refusedKeptAt == null &&
                (refusedWarning ?? "").IndexOf("runs from its companion file again at the next launch", StringComparison.Ordinal) >= 0 &&
                (refusedWarning ?? "").IndexOf("previous pet", StringComparison.Ordinal) < 0);

            // ---- the same two cases through the real library and the real settings store ----
            const string probeId = "dp-stale-pet-probe";
            string probeDirectory = Path.Combine(AppPaths.LibraryPetsDirectory, probeId);
            string storePath = Path.Combine(Path.GetTempPath(), "dp-stalepet-selftest-" + Guid.NewGuid().ToString("N") + ".json");
            string customPath = Path.Combine(Path.GetTempPath(), "dp-stalepet-custom-selftest-" + Guid.NewGuid().ToString("N") + ".json");
            // The folder side copies go to here (the launch passes the data folder), and a FILE whose path a folder
            // would have to be made under, so a side copy cannot be written.
            string keepDirectory = Path.Combine(Path.GetTempPath(), "dp-stalepet-keep-selftest-" + Guid.NewGuid().ToString("N"));
            string blockerPath = Path.Combine(Path.GetTempPath(), "dp-stalepet-blocker-selftest-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                if (Directory.Exists(probeDirectory)) Directory.Delete(probeDirectory, true);
                Directory.CreateDirectory(probeDirectory);
                File.WriteAllText(Path.Combine(probeDirectory, "animations.xml"), fresh, new UTF8Encoding(false));

                // The copy a 1.5.0 launch left: the old xml and no marker.
                var store = new AppSettingsStore(storePath, new string[0]);
                var data = new LocalData(store);
                bool seeded = data.SetXml(stale, "");
                ActiveCompanionSource.Choice live = ActiveCompanionSource.Resolve(
                    null, probeId, data.GetXml(), data.GetXmlSource(), CompanionCatalog.TryReadPetXml);
                check("stale-pet-xml: through the real library, a stale copy in settings loses to the newer companion file (" + probeId + ")",
                    seeded && live.Kind == ActiveCompanionSource.Kind.CompanionFile && live.Xml == fresh && live.ReplacedStaleCopy);

                // The launch's own write, ActiveCompanionSource.Commit, with the real store's SetXml.
                string keptAt;
                string persistWarning;
                bool refreshed = ActiveCompanionSource.Commit(live, probeId, data.SetXml, keepDirectory, out keptAt, out persistWarning);
                var reopened = new LocalData(new AppSettingsStore(storePath, new string[0]));
                string raw = File.ReadAllText(storePath);
                check("stale-pet-xml: after the launch's write the settings file holds the file's text and its pack marker",
                    refreshed && reopened.GetXml() == fresh &&
                    reopened.GetXmlSource() == ActiveCompanionSource.PackMarker(fresh) &&
                    raw.IndexOf("\"xmlSource\"", StringComparison.Ordinal) >= 0);
                // The 1.5.0 copy, replaced on its header name alone, is in its side file, byte for byte, so a user whose
                // own XML carried the companion's name has it back from the data folder even after settings.json.bak
                // has rotated away.
                check("stale-pet-xml: through the real store, the copy the file replaced on its header name is kept in a side file named by its hash",
                    refreshed && persistWarning == null && keptAt != null &&
                    keptAt == Path.Combine(keepDirectory, ActiveCompanionSource.KeptCopyFileName(stale)) &&
                    File.Exists(keptAt) && File.ReadAllText(keptAt, new UTF8Encoding(false)) == stale);

                // ORDER: with the side copy impossible, nothing is saved at all and the copy stays in settings.
                File.WriteAllText(blockerPath, "a file, so no folder can be made under it", new UTF8Encoding(false));
                int blockedSaves = 0;
                string blockedKeptAt;
                string blockedWarning;
                bool blockedSaved = ActiveCompanionSource.Commit(live, probeId, (x, s) => { blockedSaves++; return true; },
                    Path.Combine(blockerPath, "keep"), out blockedKeptAt, out blockedWarning);
                check("stale-pet-xml: when the side copy cannot be written nothing is saved, and the warning says the companion file runs again at the next launch",
                    !blockedSaved && blockedSaves == 0 && blockedKeptAt == null &&
                    (blockedWarning ?? "").IndexOf("could not be kept aside", StringComparison.Ordinal) >= 0 &&
                    (blockedWarning ?? "").IndexOf("again at the next launch", StringComparison.Ordinal) >= 0);

                // One side file per distinct copy: the same copy again (a launch after a failed save) reuses its file,
                // another copy gets its own, and a file of that name holding other text is never overwritten.
                string againAt;
                string againWarning;
                bool again = ActiveCompanionSource.Commit(live, probeId, (x, s) => true, keepDirectory, out againAt, out againWarning);
                string editedShort = Path.Combine(keepDirectory, ActiveCompanionSource.KeptCopyFileName(edited));
                Directory.CreateDirectory(keepDirectory);   // so a mutant that kept nothing still reaches this check
                File.WriteAllText(editedShort, "other text", new UTF8Encoding(false));
                string editedAt;
                string editedWarning;
                bool editedKept = ActiveCompanionSource.Commit(cost, id, (x, s) => true, keepDirectory, out editedAt, out editedWarning);
                check("stale-pet-xml: one side file per distinct copy, and a side file holding other text is never overwritten",
                    again && againAt == keptAt && editedKept &&
                    editedAt == Path.Combine(keepDirectory, ActiveCompanionSource.KeptCopyPrefix + ActiveCompanionSource.HashOf(edited) + ".xml") &&
                    File.ReadAllText(editedAt, new UTF8Encoding(false)) == edited &&
                    File.ReadAllText(editedShort, new UTF8Encoding(false)) == "other text" &&
                    Directory.GetFiles(keepDirectory, ActiveCompanionSource.KeptCopyPrefix + "*").Length == 3);

                ActiveCompanionSource.Choice relaunch = ActiveCompanionSource.Resolve(
                    null, probeId, reopened.GetXml(), reopened.GetXmlSource(), CompanionCatalog.TryReadPetXml);
                check("stale-pet-xml: through the real store, the next launch finds the copy current and replaces nothing",
                    relaunch.Kind == ActiveCompanionSource.Kind.CompanionFile && !relaunch.ReplacedStaleCopy);

                // Use's atomic write carries the marker too, and the marker survives the recovery path, where the
                // file cannot be read back and SaveMerged clones the in-memory document instead (the trap ScalePercent
                // fell into: a field missing from Clone is dropped while Save returns true).
                bool used = reopened.TrySetPetAssets(stale, "", "", ActiveCompanionSource.PackMarker(stale));
                var afterUse = new LocalData(new AppSettingsStore(storePath, new string[0]));
                bool usedKept = used && afterUse.GetXml() == stale &&
                                afterUse.GetXmlSource() == ActiveCompanionSource.PackMarker(stale);
                File.Delete(storePath);
                afterUse.SetPetMonitor("probe", 0);      // any write, to drive a save that cannot read the old file
                var recovered = new LocalData(new AppSettingsStore(storePath, new string[0]));
                check("stale-pet-xml: Use's atomic write saves the marker with the copy, and it survives a save that could not read the old file",
                    usedKept && recovered.GetXmlSource() == ActiveCompanionSource.PackMarker(stale));

                // A custom XML whose id has no companion file anywhere: it runs, and what is written back is itself.
                var customData = new LocalData(new AppSettingsStore(customPath, new string[0]));
                customData.SetXml(mine, "");
                ActiveCompanionSource.Choice own = ActiveCompanionSource.Resolve(
                    null, probeId + "-none", customData.GetXml(), customData.GetXmlSource(), CompanionCatalog.TryReadPetXml);
                bool ownWritten = own.Xml != null && customData.SetXml(own.Xml, own.Source);
                var customReopened = new LocalData(new AppSettingsStore(customPath, new string[0]));
                check("stale-pet-xml: through the real library, a custom XML with no companion file runs and stays in settings unchanged",
                    own.Kind == ActiveCompanionSource.Kind.SettingsCopy && own.Xml == mine && ownWritten &&
                    customReopened.GetXml() == mine);
                // The positive control for the clean-up check below: there was something to remove.
                check("WITNESS stale-pet-xml: the probe companion file, both settings probes, the side-copy folder and the blocker exist before the clean-up",
                    File.Exists(Path.Combine(probeDirectory, "animations.xml")) && File.Exists(storePath) &&
                    File.Exists(customPath) && Directory.Exists(keepDirectory) && File.Exists(blockerPath));
            }
            catch (Exception ex)
            {
                check("stale-pet-xml: the real library and settings probe ran -- threw " + ex.GetType().Name + ": " + ex.Message, false);
            }
            finally
            {
                try { if (Directory.Exists(probeDirectory)) Directory.Delete(probeDirectory, true); }
                catch (Exception ex) { sb.AppendLine("NOTE: stale-pet probe cleanup threw " + ex.GetType().Name + ": " + ex.Message); }
                DeleteSettingsProbe(storePath);
                DeleteSettingsProbe(customPath);
                try { if (Directory.Exists(keepDirectory)) Directory.Delete(keepDirectory, true); }
                catch (Exception ex) { sb.AppendLine("NOTE: stale-pet side-copy cleanup threw " + ex.GetType().Name + ": " + ex.Message); }
                try { if (File.Exists(blockerPath)) File.Delete(blockerPath); }
                catch (Exception ex) { sb.AppendLine("NOTE: stale-pet blocker cleanup threw " + ex.GetType().Name + ": " + ex.Message); }
            }
            check("stale-pet-xml: the probe companion, both settings probes, the side-copy folder and the blocker were removed",
                !Directory.Exists(probeDirectory) && !File.Exists(storePath) && !File.Exists(storePath + ".bak") &&
                !File.Exists(storePath + ".lock") && !File.Exists(customPath) && !File.Exists(customPath + ".bak") &&
                !File.Exists(customPath + ".lock") && !Directory.Exists(keepDirectory) && !File.Exists(blockerPath));
        }

        /// <summary>A stream that holds more than it admits to: Length reports a smaller number than the
        /// bytes Read hands out, which is what a file that grew after it was opened looks like (F271).</summary>
        private sealed class UnderstatedLengthStream : MemoryStream
        {
            private readonly long claimed;
            public UnderstatedLengthStream(byte[] contents, long claimedLength) : base(contents, false) { claimed = claimedLength; }
            public override long Length { get { return claimed; } }
        }

        /// <summary>
        /// A reflected member that must exist, or a MissingMemberException NAMING it (N-deadcode-08, RA-255).
        /// Until 2026-10-01 a renamed or re-scoped member surfaced as a bare NullReferenceException from its
        /// first use, and the single catch recorded "EXC: NullReferenceException: Object reference not set..."
        /// with no member or check name, skipping the rest of the suite; the EXC line now carries the member.
        /// </summary>
        private static T Require<T>(T member, string what) where T : class
        {
            if (member == null) throw new MissingMemberException("reflected member not found: " + what);
            return member;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr hWnd, int index);

        /// <summary>A window's extended style as the system holds it, which is where its topmost bit lives: the
        /// speech-bubble check reads the real window rather than anything the form says about itself.</summary>
        private static int SpeechExStyle(IntPtr window)
        {
            const int GWL_EXSTYLE = -20;
            return GetWindowLong(window, GWL_EXSTYLE);
        }

        /// <summary>The pet stand-down check's real z-order call, made from its seam only with SWP_NOACTIVATE among the
        /// flags (N-host-fixes-02): the window's own topmost bit is what decides the next change, so the check has to
        /// move it, and never with a call that could activate a window on the machine running this.</summary>
        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowPos")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool PetSetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        private static object MemberValue(Type t, object instance, string name)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f != null) return f.GetValue(instance);
            PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (p != null) return p.GetValue(instance, new object[0]);
            throw new MissingMemberException(t.FullName + "." + name);
        }
    }
}
