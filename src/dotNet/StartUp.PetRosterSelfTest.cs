using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace DesktopAICompanion
{
    public partial class FormCompanion
    {
        // No form in this fixture may acquire a native window, even if a future engine change tries to show it.
        internal sealed class RosterProbe : FormCompanion
        {
            internal static bool WindowRequested;
            internal int Respawns;
            internal bool RefuseRespawn;

            internal RosterProbe(Animations animations, Xml xml) : base(animations, xml) { }
            protected override void CreateHandle()
            {
                WindowRequested = true;
                throw new InvalidOperationException("The roster fixture tried to create a window.");
            }
            internal override void RespawnAfterTickFault()
            {
                Respawns++;
                if (RefuseRespawn) throw new InvalidOperationException("Synthetic recovery failure.");
            }
            internal void Borrow(Image frame)
            {
                RenderCurrentFrame(frame);
                // A real layered-window push caches this borrowed frame. Seed it without opening a window.
                _pushedFrame = frame;
            }
            internal Image LastPushedFrame { get { return _pushedFrame; } }
            internal void AlreadyPlayingFarewell() { CurrentAnimation.ID = Animations.AnimationKill = 1; }
        }
    }

    public sealed partial class StartUp
    {
        internal const string PetRosterSelfTestFlag = "--pet-roster-selftest";

        // Initializes the ordinary roster fields without starting the tray, modules, or a timer.
        private StartUp() { }

        /// <summary>The real PersistMix on a host with nothing on screen, as closing its last pet leaves it, for the
        /// unreadable-settings case of --preferences-selection-selftest (N-settings-unreadable-refusal-01).</summary>
        internal static void PersistEmptyMixForSelfTest()
        {
            new StartUp().PersistMix();
        }

        // The same bare host, bound to a headless tray icon: ProcessIcon(availability, send) creates no NotifyIcon, so
        // SetIcon and EnsureDefaultIcon return before any icon work and nothing reaches the notification area.
        private StartUp(ProcessIcon headlessIcon, bool bareForSelfTest)
        {
            if (!bareForSelfTest) throw new ArgumentException("Only a self-test builds a bare host.", nameof(bareForSelfTest));
            pi = headlessIcon;
        }

        /// <summary>
        /// The real LoadNewXMLFromString on a bare host with a headless tray icon and nothing on screen, for the
        /// unreadable-settings case of --preferences-selection-selftest (N-settings-unreadable-refusal-01, codexg's
        /// round-4 delta review). Its write is expected to be refused, which takes the rollback before any pet is closed
        /// or the spawn timer started. Says what it returned and what the rollback left: the timer as it was, the host's
        /// own companion untouched, and the staged set's active binding released.
        /// </summary>
        internal static string StageRefusedPetForSelfTest(string strXml)
        {
            int balloons = 0;
            using (var icon = new ProcessIcon(() => ProcessIcon.BalloonAvailability.Hidden, (title, text, click) => { balloons++; return false; }))
            {
                var host = new StartUp(icon, bareForSelfTest: true);
                try
                {
                    bool timerEnabled = host.timer1.Enabled;
                    object timerTag = host.timer1.Tag;
                    int timerInterval = host.timer1.Interval;
                    bool loaded = host.LoadNewXMLFromString(strXml, false);
                    bool timerAsBefore = host.timer1.Enabled == timerEnabled && ReferenceEquals(host.timer1.Tag, timerTag) &&
                        host.timer1.Interval == timerInterval;
                    bool hostUntouched = host.xml == null && host.animations == null && host.iSheeps == 0;
                    return "returned " + loaded + "; timer as before " + timerAsBefore + "; host companion untouched " + hostUntouched +
                        "; active binding released " + (Animations.Xml == null) + "; balloons " + balloons;
                }
                finally
                {
                    // The bare host's own timer, and anything an unexpected success left it holding (codexh's round-5 read):
                    // a regression that started the timer or kept the staged pair cannot outlive the fixture.
                    host.timer1.Stop();
                    host.timer1.Dispose();
                    if (host.animations != null) { host.animations.Dispose(); host.animations = null; }
                    if (host.xml != null) { host.xml.Dispose(); host.xml = null; }
                }
            }
        }

        internal static bool RunPetRosterSelfTest()
        {
            var output = new StringBuilder();
            bool passed = true;
            void Check(string label, Func<bool> exercise)
            {
                bool ok = false;
                try { ok = exercise() && !FormCompanion.RosterProbe.WindowRequested; }
                catch (Exception ex) { output.AppendLine(ex.ToString()); }
                output.AppendLine((ok ? "PASS: " : "FAIL: ") + label);
                passed &= ok;
            }

            string root = Path.Combine(Path.GetTempPath(), "pet-roster-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            LocalData saved = Program.MyData;
            try
            {
                using (var hash = SHA256.Create())
                using (var stream = File.OpenRead(typeof(StartUp).Assembly.Location))
                    output.AppendLine("ROSTER_HOST_SHA256=" + BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant());

                var store = new AppSettingsStore(Path.Combine(root, "settings.json"), new string[0]);
                Program.MyData = new LocalData(store);

                Check("C20_FAULT_ROSTER", delegate
                {
                    var host = new StartUp();
                    using (var xml = ProbeXml())
                    using (var animations = new Animations(xml))
                    using (var broken = new FormCompanion.RosterProbe(animations, xml))
                    using (var other = new FormCompanion.RosterProbe(animations, xml))
                    using (var defaultPet = new FormCompanion.RosterProbe(animations, xml))
                    {
                        var extra = host.registry.Add("fixture-extra", xml, animations);
                        host.AdmitPet(broken, extra);
                        host.AdmitPet(other, extra);
                        host.AdmitPet(defaultPet, null);
                        host.PersistMix();
                        var savedMix = Program.MyData.GetPetMix();
                        // No frame sequence was supplied. NextStep throws inside the actual classic timer catch.
                        bool first = !broken.StepForSelfTest() && !broken.IsDisposed && host.iSheeps == 3;
                        bool second = !broken.StepForSelfTest() && !broken.IsDisposed && host.iSheeps == 3;
                        bool third = !broken.StepForSelfTest() && broken.IsDisposed && broken.Respawns == 2;
                        // The default pet fails its first recovery, reaching the second close site in that catch.
                        defaultPet.RefuseRespawn = true;
                        bool recovery = !defaultPet.StepForSelfTest() && defaultPet.IsDisposed && defaultPet.Respawns == 1;
                        var live = host.OnScreenMix();
                        bool roster = first && second && third && recovery && host.iSheeps == 1 &&
                            live.Count == 1 && live[0].Id == extra.Id && live[0].Count == 1 &&
                            ReferenceEquals(host.DefaultSpeaker(), other) && !other.Visible &&
                            AppSettingsDocument.PetMixEquals(savedMix, new LocalData(store).GetPetMix());
                        // N-hostrt-b-guard-followups-01 F8: the two pets the faults disposed left the roster as they were
                        // disposed (asserted above), so the shutdown that follows meets only the live one and asks no
                        // disposed pet for a farewell; a Kill on a disposed pet would throw out of this check. What the
                        // shutdown retired is recorded, and C20_SHUTDOWN_ROSTER owns that it retires every pet.
                        host.shuttingDown = true;
                        host.RetireAllPets();
                        output.AppendLine("INFO: C20_FAULT_ROSTER shutdown after the fault disposals: roster " + host.iSheeps +
                            ", live pet disposed " + other.IsDisposed);
                        return roster;
                    }
                });
                Check("C20_BORROWED_FRAME", delegate
                {
                    using (var xml = ProbeXml())
                    using (var animations = new Animations(xml))
                    using (var a = new FormCompanion.RosterProbe(animations, xml))
                    using (var b = new FormCompanion.RosterProbe(animations, xml))
                    {
                        Bitmap frame = xml.GetSpriteFrame(0, false);
                        a.Borrow(frame);
                        b.Borrow(frame);
                        bool both = ReferenceEquals(a.TickFrameForSelfTest, frame) && ReferenceEquals(b.TickFrameForSelfTest, frame) &&
                            ReferenceEquals(a.LastPushedFrame, frame) && ReferenceEquals(b.LastPushedFrame, frame);
                        a.Close();
                        return both && a.TickFrameForSelfTest == null && a.LastPushedFrame == null &&
                            ReferenceEquals(b.TickFrameForSelfTest, frame) && ReferenceEquals(b.LastPushedFrame, frame) &&
                            frame.GetPixel(0, 0).ToArgb() == Color.Coral.ToArgb();
                    }
                });
                Check("C20_FAREWELL_OWNER", delegate
                {
                    var host = new StartUp();
                    using (var xml = ProbeXml())
                    using (var animations = new Animations(xml))
                    using (var a = new FormCompanion.RosterProbe(animations, xml))
                    using (var b = new FormCompanion.RosterProbe(animations, xml))
                    {
                        // N-hostrt-b-guard-followups-01 F11(a): the retiring pet is of a type the mix counts and is not
                        // born, so the mix can tell whether it left the roster (a transient or born pet is left out of the
                        // mix either way). The born-pet cleanup is kept on b.
                        var extra = host.registry.Add("fixture-farewell", xml, animations);
                        host.AdmitPet(a, extra);
                        host.AdmitPet(b, extra);
                        host.bornPets.Add(b);
                        int releases = 0;
                        host.registry.EntryDisposed = ignored => releases++;
                        List<CompanionCountEntry> before = host.OnScreenMix();
                        a.AlreadyPlayingFarewell();
                        bool killed = host.KillSheep(a);
                        List<CompanionCountEntry> during = host.OnScreenMix();
                        output.AppendLine("INFO: C20_FAREWELL_OWNER mix before retirement " + MixText(before) +
                            ", during the farewell " + MixText(during));
                        bool retired = killed && !a.IsDisposed && extra.RefCount == 2 && !extra.IsTransient &&
                            before.Count == 1 && before[0].Id == extra.Id && before[0].Count == 1 &&
                            during.Count == 0 && !host.KillSheep(a);
                        a.Close();
                        a.Dispose();
                        bool survived = extra.RefCount == 1 && host.bornPets.Contains(b) &&
                            extra.Xml.GetSpriteFrame(0, false).GetPixel(0, 0).ToArgb() == Color.Coral.ToArgb();
                        host.RetireTickPet(b);
                        return retired && survived && !host.bornPets.Contains(b) && extra.RefCount == 0 && releases == 1 &&
                            extra.Xml == null && host.iSheeps == 0;
                    }
                });
                Check("C20_EXPLICIT_REMOVE", delegate
                {
                    var host = new StartUp();
                    using (var xml = ProbeXml())
                    using (var animations = new Animations(xml))
                    using (var first = new FormCompanion.RosterProbe(animations, xml))
                    using (var second = new FormCompanion.RosterProbe(animations, xml))
                    {
                        bool? detachedAtFirstClose = null;
                        first.Disposed += delegate
                        {
                            // Kill can call both Close and Dispose. A second notification must not replace the first.
                            if (!detachedAtFirstClose.HasValue)
                                detachedAtFirstClose = host.iSheeps == 1 && ReferenceEquals(host.sheeps[0], second);
                        };
                        host.AdmitPet(first, null);
                        host.AdmitPet(second, null);
                        host.PersistMix();
                        bool removed = host.KillSheep(first);
                        var mix = new LocalData(store).GetPetMix();
                        bool durable = mix.Count == 1 && mix[0].Count == 1 && string.IsNullOrEmpty(mix[0].Id);
                        host.reloadInProgress = true;
                        host.KillSheep(second);
                        return removed && detachedAtFirstClose == true && durable && !host.KillSheep(first) &&
                            AppSettingsDocument.PetMixEquals(mix, new LocalData(store).GetPetMix());
                    }
                });
                Check("C20_SHUTDOWN_ROSTER", delegate
                {
                    var host = new StartUp();
                    using (var xml = ProbeXml())
                    using (var animations = new Animations(xml))
                    using (var a = new FormCompanion.RosterProbe(animations, xml))
                    using (var b = new FormCompanion.RosterProbe(animations, xml))
                    {
                        host.AdmitPet(a, null);
                        host.AdmitPet(b, null);
                        host.PersistMix();
                        var before = new LocalData(store).GetPetMix();
                        host.shuttingDown = true;
                        host.RetireAllPets();
                        return a.IsDisposed && b.IsDisposed && host.iSheeps == 0 && before.Count == 1 &&
                            before[0].Count == 2 && AppSettingsDocument.PetMixEquals(before, new LocalData(store).GetPetMix());
                    }
                });
            }
            catch (Exception ex) { passed = false; output.AppendLine("EXC: " + ex); }
            finally
            {
                Program.MyData = saved;
                Directory.Delete(root, true);
            }
            output.AppendLine(passed ? "RESULT=PASS" : "RESULT=FAIL");
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "dp-pet-roster-selftest.txt"), output.ToString());
            Console.Write(output.ToString());
            return passed;
        }

        private static string MixText(List<CompanionCountEntry> mix)
        {
            var text = new StringBuilder("[");
            foreach (CompanionCountEntry entry in mix)
                text.Append(text.Length > 1 ? ", " : "").Append(entry.Id ?? "(default)").Append(':').Append(entry.Count);
            return text.Append(']').ToString();
        }

        private static Xml ProbeXml()
        {
            var frame = new Bitmap(2, 2);
            frame.SetPixel(0, 0, Color.Coral);
            return new Xml(new List<Bitmap> { frame }, 2, 2, true);
        }
    }
}
