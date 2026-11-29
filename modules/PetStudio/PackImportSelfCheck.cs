using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DesktopAICompanion.ModuleKit;
using DesktopAICompanion.Modules;
using DesktopAICompanion.Tools.ShimejiConvert;
using DesktopAICompanion.Tools.ShimejiConvert.Shimeji;

namespace DesktopAICompanion.PetStudioModule
{
    /// <summary>
    /// The whole-pack import's checks (1.3.0), run by PetStudioModule.SelfTest. The rules are driven through
    /// <see cref="PackImport"/> with a counting converter and a recording ICompanionManager; the real converter runs on
    /// a SYNTHETIC pack written under this run's TEMP (three image sets of generated pixel blocks and a minimal conf,
    /// the shape of the converter's own PackConversionSelfTest fixture), never on a real skin. Every label is unique
    /// and its variable part comes last, because tests/mutate-selftest-guards.py matches labels by substring.
    /// </summary>
    internal static class PackImportSelfCheck
    {
        /// <summary>The host's id pattern, SecureDownload.SafeIdPattern (src/dotNet/SecureDownload.cs), which a module
        /// cannot call; the device names are checked separately through PackImport.IsDeviceName's own list.</summary>
        private static readonly Regex HostIdPattern =
            new Regex(@"\A[a-z0-9](?:[a-z0-9._-]{0,62}[a-z0-9])?\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        internal static void SelfCheckPackImport(SelfTestProbe probe)
        {
            CheckOptions(probe);
            CheckHelperDefault(probe);
            CheckGuard(probe);
            CheckIds(probe);
            CheckWithSyntheticPack(probe);
            CheckRecovery(probe);
            CheckSoundRecovery(probe);
            CheckRefusedRecovery(probe);
        }

        // ---- N-studio-helper-role-default-01: a member the source makes a helper starts as a hidden helper ----

        /// <summary>
        /// A SYNTHETIC pack (configuration only, generated here): Alpha, the main member, breeds Needle and Epsilon and
        /// transforms into Gamma. Needle's behaviours are all Hidden and both its sequences end in a SelfDestruct (one through
        /// a nested sequence), so it starts as a hidden helper. Gamma is a target with one visible behaviour, Delta has
        /// Needle's shape but nothing names it, and Epsilon is a hidden target whose sequence ends in a Stay: each stays a
        /// visible form. The author's choice for Needle is then sent as made.
        /// </summary>
        private static void CheckHelperDefault(SelfTestProbe probe)
        {
            string scratch = Path.Combine(Path.GetTempPath(), "dp-petstudio-helper-default-" + Guid.NewGuid().ToString("N"));
            try
            {
                string packRoot = Path.Combine(scratch, "Helper Pack");
                Func<string, XElement> stay = name => new XElement("Action", new XAttribute("Name", name), new XAttribute("Type", "Stay"),
                    new XElement("Animation", new XElement("Pose", new XAttribute("Image", "/p.png"), new XAttribute("ImageAnchor", "2,3"),
                        new XAttribute("Duration", 2), new XAttribute("Velocity", "0,0"))));
                Func<string, string, string, XElement> embedded = (name, cls, extra) =>
                {
                    XElement a = stay(name);
                    a.SetAttributeValue("Type", "Embedded");
                    a.SetAttributeValue("Class", "com.group_finity.mascot.action." + cls);
                    if (extra != null) a.SetAttributeValue(cls == "Transform" ? "TransformMascot" : "BornMascot", extra);
                    return a;
                };
                Func<string, string[], XElement> sequence = (name, steps) => new XElement("Action", new XAttribute("Name", name),
                    new XAttribute("Type", "Sequence"), steps.Select(s => new XElement("ActionReference", new XAttribute("Name", s))));
                Func<string, string, bool, XElement> behaviour = (name, action, hidden) => new XElement("Behavior", new XAttribute("Name", name),
                    new XAttribute("Action", action), new XAttribute("Frequency", hidden ? 0 : 1), new XAttribute("Hidden", hidden ? "true" : "false"));
                Action<string, XElement[], XElement[]> member = (key, actions, behaviours) =>
                {
                    string conf = Path.Combine(packRoot, "img", key, "conf");
                    Directory.CreateDirectory(conf);
                    File.WriteAllText(Path.Combine(conf, "actions.xml"), new XDocument(new XElement("Mascot", new XElement("ActionList", actions))).ToString());
                    File.WriteAllText(Path.Combine(conf, "behaviors.xml"), new XDocument(new XElement("Mascot", new XElement("BehaviorList", behaviours))).ToString());
                };
                member("Alpha", new[] { stay("Stand"), embedded("Throw", "Breed", "Needle"), embedded("Toss", "Breed", "Epsilon"), embedded("Change", "Transform", "Gamma") },
                    new[] { behaviour("Main", "Stand", false), behaviour("Throwing", "Throw", false), behaviour("Tossing", "Toss", false), behaviour("Changing", "Change", false) });
                member("Needle", new[] { sequence("Fly", new[] { "Drift", "Finish" }), sequence("Finish", new[] { "Vanish" }), stay("Drift"), embedded("Vanish", "SelfDestruct", null) },
                    new[] { behaviour("Fly", "Fly", true), behaviour("Finish", "Finish", true) });
                member("Gamma", new[] { sequence("Fly", new[] { "Drift", "Vanish" }), stay("Drift"), embedded("Vanish", "SelfDestruct", null) },
                    new[] { behaviour("Fly", "Fly", true), behaviour("Main", "Drift", false) });
                member("Delta", new[] { sequence("Fly", new[] { "Drift", "Vanish" }), stay("Drift"), embedded("Vanish", "SelfDestruct", null) },
                    new[] { behaviour("Fly", "Fly", true) });
                member("Epsilon", new[] { sequence("Fly", new[] { "Vanish", "Drift" }), stay("Drift"), embedded("Vanish", "SelfDestruct", null) },
                    new[] { behaviour("Fly", "Fly", true) });

                List<string> keys = PackImport.ListMemberKeys(packRoot);
                HashSet<string> shaped = PackImport.HelperShapedKeys(packRoot, keys, "Alpha");
                List<PackMemberChoice> rows = PackImport.DefaultChoices(keys, "Alpha", shaped);
                Func<string, PackMemberChoice> row = key => rows.FirstOrDefault(r => r.Key == key);
                string seen = string.Join(", ", rows.Select(r => r.Key + "=" + r.Role + (r.Hidden ? "/hidden" : "")));
                probe.Check("helper default: a member the source reaches only as a Breed or Transform target, all Hidden and ending in "
                    + "SelfDestruct, starts as a hidden helper (" + seen + ")",
                    row("Needle") != null && row("Needle").Role == PackImport.RoleHelper && row("Needle").Hidden);
                probe.Check("helper default: WITNESS a target with a visible behaviour, one nothing names and one not ending in SelfDestruct "
                    + "stay visible forms (" + seen + ")",
                    keys.Count == 5 && row("Alpha").Role == PackImport.RoleMain && !row("Alpha").Hidden
                    && new[] { "Gamma", "Delta", "Epsilon" }.All(k => row(k) != null && row(k).Role == PackImport.RoleForm && !row(k).Hidden));

                // The author's choice wins: Needle put back to a visible form is sent as one, explicitly.
                row("Needle").Role = PackImport.RoleForm;
                row("Needle").Hidden = PackImport.DefaultHidden("Needle", PackImport.RoleForm);
                string refusal;
                PackConversionOptions chosen = PackImport.SelectPackOptions(rows, "Alpha", null, null, out refusal);
                probe.Check("helper default: the author's override is kept: Needle changed to a visible form is sent as one ("
                    + (refusal ?? "built") + ")",
                    chosen != null && chosen.Members["Needle"].Role == PackImport.RoleForm && chosen.Members["Needle"].Hidden == false);
            }
            catch (Exception ex) { probe.Check("the helper default checks ran without an exception: " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch { }
            }
        }

        // ---- decision 64: strict by default; "Import with recovery" is the author's choice, shown before Install ----

        private static void CheckRecovery(SelfTestProbe probe)
        {
            string scratch = Path.Combine(Path.GetTempPath(), "dp-petstudio-recovery-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (bool scripted in new[] { false, true })
                {
                    string packRoot = Path.Combine(scratch, scripted ? "Scripted Pack" : "Dangling Pack");
                    // Round 8: the plain pack has a second member with its own dangling entry, so the status's count is
                    // the pack's, not one member's, and the strict refusal prepares no member at all.
                    foreach (string key in scripted ? new[] { "Alpha" } : new[] { "Alpha", "Beta" })
                    {
                        WriteMember(packRoot, key, null);
                        string behaviours = Path.Combine(packRoot, "img", key, "conf", "behaviors.xml");
                        XDocument document = XDocument.Load(behaviours);
                        var entry = new XElement("BehaviorReference", new XAttribute("Name", "Ghost"), new XAttribute("Action", "Stand"), new XAttribute("Frequency", 1));
                        if (scripted) entry.Add(new XAttribute("Condition", "${mascot.lookRight}"));
                        document.Root.Element("BehaviorList").Elements("Behavior").First().Add(new XElement("NextBehaviorList", new XAttribute("Add", "true"), entry));
                        File.WriteAllText(behaviours, document.ToString());
                    }
                    string refusal;
                    PackConversionOptions options = PackImport.SelectPackOptions(PackImport.DefaultChoices(PackImport.ListMemberKeys(packRoot), "Alpha"),
                        "Alpha", null, null, out refusal);
                    PackConversionResult strict = options == null ? null : PackImport.ConvertGuarded(packRoot, options, PackImport.ConvertWithEngine, out refusal);
                    if (scripted)
                    {
                        probe.Check("WITNESS a next entry under a scripted condition refuses, and recovery is not offered for it: " + (strict == null ? refusal : strict.Error),
                            strict != null && !strict.Accepted && strict.Errors.Any(e => e.Contains("TICK_NEXT_MISSING_SCRIPTED"))
                            && !PackImport.OffersRecovery(strict, options) && PackImport.RecoveryNote(strict, options) == null);
                        continue;
                    }
                    probe.Check("WITNESS Studio imports strictly: its pack options select no recovery, and a next entry naming no behaviour refuses the pack by name: "
                        + (strict == null ? refusal : strict.Error),
                        options != null && !options.RecoverMissingNext && strict != null && !strict.Accepted
                        && strict.Errors.Any(e => e.Contains("TICK_NEXT_MISSING: image set 'Alpha', behaviour 'Main': the next entry 'Ghost'")));
                    string strictSummary = strict == null ? refusal : PackImport.Summary(strict, "Dangling Pack");
                    probe.Check("a refused pack with no member prepared does not offer to open one: " + strictSummary,
                        strictSummary.StartsWith("\u2717 Pack 'Dangling Pack': not accepted (0 of 2 member(s) prepared), so it cannot be installed.", StringComparison.Ordinal)
                        && strictSummary.IndexOf("can still be opened", StringComparison.Ordinal) < 0);
                    string strictStatus = PackImport.StatusPrefix(strict, options, "Dangling Pack");
                    probe.Check("WITNESS a strict pack's status says nothing about recovery: " + strictStatus,
                        strictStatus.StartsWith("Pack 'Dangling Pack' not accepted: ", StringComparison.Ordinal)
                        && strictStatus.IndexOf("Converted with recovery", StringComparison.Ordinal) < 0);
                    string note = PackImport.RecoveryNote(strict, options);
                    probe.Check("the strict refusal installs nothing and offers '" + PackImport.RecoveryAction + "', saying why: " + note,
                        strict != null && !PackImport.CanInstall(strict, true) && PackImport.OffersRecovery(strict, options)
                        && note != null && note.Contains(PackImport.RecoveryAction));
                    PackConversionOptions recovering = PackImport.WithRecovery(options);
                    probe.Check("choosing recovery converts with a copy: the strict options are unchanged",
                        !ReferenceEquals(recovering, options) && recovering.RecoverMissingNext && !options.RecoverMissingNext
                        && recovering.MainMember == options.MainMember && recovering.Members.Count == options.Members.Count);
                    PackConversionResult recovered = PackImport.ConvertGuarded(packRoot, recovering, PackImport.ConvertWithEngine, out refusal);
                    string summary = recovered == null ? refusal : PackImport.Summary(recovered, "Dangling Pack") + "\n" + PackImport.RecoveryNote(recovered, recovering);
                    probe.Check("WITNESS with recovery chosen, the pack report lists the dropped entry once, before Install: " + summary,
                        recovered != null && recovered.Accepted && PackImport.CanInstall(recovered, true) && !PackImport.OffersRecovery(recovered, recovering)
                        && summary.Split('\n').Count(l => l.StartsWith("\u26A0 Image set 'Alpha': Behaviour 'Main': the next entry 'Ghost' names no root behaviour and was dropped", StringComparison.Ordinal)) == 1
                        && summary.Contains("policy:next-missing-dropped"));
                    // Round 8: the status the analysis verdict follows keeps saying so, with the pack's count.
                    string recoveredStatus = recovered == null ? refusal : PackImport.StatusPrefix(recovered, recovering, "Dangling Pack");
                    probe.Check("the pack status keeps saying it was converted with recovery, and how many entries were dropped: " + recoveredStatus,
                        recoveredStatus == "Pack 'Dangling Pack' accepted. Converted with recovery: 2 dropped next entry(s), each listed in the pack report. "
                        && PackImport.DroppedByRecovery(recovered) == 2);
                    probe.Check("WITNESS each recovered member's row counts its dropped entry (PD-1): "
                        + (recovered == null ? refusal : string.Join(" | ", recovered.Members.Select(m => PackImport.MemberRow(m, recovering)))),
                        recovered != null && recovered.Members.Count == 2 && recovered.Members.All(m =>
                            m.Residue.Dropped.Count(i => i.Detail.Contains(PackImport.RecoveryPolicy)) == 1
                            && PackImport.MemberRow(m, recovering).IndexOf("   0 not converted", StringComparison.Ordinal) < 0));
                }
            }
            catch (Exception ex) { probe.Check("the recovery checks ran without an exception: " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>
        /// pf/sound-limits: a pack refused only for a played clip the host cannot carry (here 61 s of 8 kHz 8-bit mono, past
        /// the 60 s the host decodes) is refused strictly and offers recovery, saying why; with recovery chosen it is
        /// accepted, the clip is one warning line in the pack report and one "Dropped entirely" item in the member's
        /// import-loss text, and the status counts it. The clip is generated here.
        /// </summary>
        private static void CheckSoundRecovery(SelfTestProbe probe)
        {
            string scratch = Path.Combine(Path.GetTempPath(), "dp-petstudio-sound-recovery-" + Guid.NewGuid().ToString("N"));
            try
            {
                string packRoot = Path.Combine(scratch, "Sound Pack");
                WriteMember(packRoot, "Alpha", null);
                string actions = Path.Combine(packRoot, "img", "Alpha", "conf", "actions.xml");
                XDocument document = XDocument.Load(actions);
                document.Descendants("Pose").First().SetAttributeValue("Sound", "/long.wav");
                File.WriteAllText(actions, document.ToString());
                Directory.CreateDirectory(Path.Combine(packRoot, "sound"));
                File.WriteAllBytes(Path.Combine(packRoot, "sound", "long.wav"), Wave8BitMono(8000, 61 * 8000));
                string refusal;
                PackConversionOptions options = PackImport.SelectPackOptions(PackImport.DefaultChoices(PackImport.ListMemberKeys(packRoot), "Alpha"),
                    "Alpha", null, null, out refusal);
                PackConversionResult strict = options == null ? null : PackImport.ConvertGuarded(packRoot, options, PackImport.ConvertWithEngine, out refusal);
                string note = PackImport.RecoveryNote(strict, options);
                probe.Check("a clip the host cannot carry refuses the pack strictly and offers '" + PackImport.RecoveryAction + "', saying why: "
                    + (strict == null ? refusal : strict.Error) + " / " + note,
                    strict != null && !strict.Accepted && strict.Errors.Any(e => e.Contains("TICK_SOUND_DECODE_LIMIT: clip '/long.wav'"))
                    && PackImport.OffersRecovery(strict, options) && note != null && note.Contains(PackImport.RecoveryAction)
                    && note.Contains("sound clips") && !note.Contains("next lists"));
                PackConversionOptions recovering = PackImport.WithRecovery(options);
                PackConversionResult recovered = PackImport.ConvertGuarded(packRoot, recovering, PackImport.ConvertWithEngine, out refusal);
                string summary = recovered == null ? refusal : PackImport.Summary(recovered, "Sound Pack") + "\n" + PackImport.RecoveryNote(recovered, recovering);
                PackMemberConversionResult alpha = recovered == null ? null : recovered.Members.FirstOrDefault(m => m.SourceKey == "Alpha");
                string loss = alpha == null ? "" : alpha.Residue.ToText("Alpha");
                probe.Check("WITNESS with recovery chosen, the pack is accepted and the dropped clip is one warning in the pack report and one "
                    + "'Dropped entirely' item in the import-loss text: " + summary + " / " + loss,
                    recovered != null && recovered.Accepted && PackImport.CanInstall(recovered, true) && !PackImport.OffersRecovery(recovered, recovering)
                    && summary.Split('\n').Count(l => l.StartsWith("\u26A0 Image set 'Alpha': Sound '/long.wav': the clip decodes to 61.0 s", StringComparison.Ordinal)) == 1
                    && summary.Contains(PackImport.SoundRecoveryPolicy)
                    && loss.Contains("Dropped entirely (1):") && loss.Contains("  - Sound '/long.wav': the clip decodes to 61.0 s"));
                string status = recovered == null ? refusal : PackImport.StatusPrefix(recovered, recovering, "Sound Pack");
                probe.Check("the pack status says it was converted with recovery and counts the dropped clip: " + status,
                    status == "Pack 'Sound Pack' accepted. Converted with recovery: 0 dropped next entry(s) and 1 dropped sound clip(s), each listed in the pack report. "
                    && PackImport.DroppedClipsByRecovery(recovered) == 1 && PackImport.DroppedByRecovery(recovered) == 0);
            }
            catch (Exception ex) { probe.Check("the sound recovery checks ran without an exception: " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>
        /// Review of 52fe1fab: a retry with recovery that is itself refused says so and gives no install advice. Alpha has a
        /// clip past 60 s, which recovery drops; Beta a next entry naming no behaviour under a scripted condition, which
        /// recovery does not lift (TICK_NEXT_MISSING_SCRIPTED). The strict refusal offers recovery for Alpha's clip; the
        /// retry is refused for Beta's entry, and its note and status must not read as a recovered pack.
        /// </summary>
        private static void CheckRefusedRecovery(SelfTestProbe probe)
        {
            string scratch = Path.Combine(Path.GetTempPath(), "dp-petstudio-refused-recovery-" + Guid.NewGuid().ToString("N"));
            try
            {
                string packRoot = Path.Combine(scratch, "Stubborn Pack");
                WriteMember(packRoot, "Alpha", null);
                WriteMember(packRoot, "Beta", null);
                string actions = Path.Combine(packRoot, "img", "Alpha", "conf", "actions.xml");
                XDocument alpha = XDocument.Load(actions);
                alpha.Descendants("Pose").First().SetAttributeValue("Sound", "/long.wav");
                File.WriteAllText(actions, alpha.ToString());
                Directory.CreateDirectory(Path.Combine(packRoot, "sound"));
                File.WriteAllBytes(Path.Combine(packRoot, "sound", "long.wav"), Wave8BitMono(8000, 61 * 8000));
                string behaviours = Path.Combine(packRoot, "img", "Beta", "conf", "behaviors.xml");
                XDocument beta = XDocument.Load(behaviours);
                beta.Root.Element("BehaviorList").Elements("Behavior").First().Add(new XElement("NextBehaviorList", new XAttribute("Add", "true"),
                    new XElement("BehaviorReference", new XAttribute("Name", "Ghost"), new XAttribute("Action", "Stand"), new XAttribute("Frequency", 1),
                        new XAttribute("Condition", "${mascot.lookRight}"))));
                File.WriteAllText(behaviours, beta.ToString());
                string refusal;
                PackConversionOptions options = PackImport.SelectPackOptions(PackImport.DefaultChoices(PackImport.ListMemberKeys(packRoot), "Alpha"),
                    "Alpha", null, null, out refusal);
                PackConversionResult strict = options == null ? null : PackImport.ConvertGuarded(packRoot, options, PackImport.ConvertWithEngine, out refusal);
                probe.Check("WITNESS the strict pack is refused for both members and offers recovery for Alpha's clip: " + (strict == null ? refusal : string.Join(" | ", strict.Errors)),
                    strict != null && !strict.Accepted && PackImport.OffersRecovery(strict, options)
                    && strict.Errors.Any(e => e.Contains("TICK_SOUND_DECODE_LIMIT")) && strict.Errors.Any(e => e.Contains("TICK_NEXT_MISSING_SCRIPTED")));
                PackConversionOptions recovering = PackImport.WithRecovery(options);
                PackConversionResult retried = PackImport.ConvertGuarded(packRoot, recovering, PackImport.ConvertWithEngine, out refusal);
                string note = PackImport.RecoveryNote(retried, recovering);
                string status = retried == null ? refusal : PackImport.StatusPrefix(retried, recovering, "Stubborn Pack");
                probe.Check("a retry with recovery that is itself refused says so, with no install advice, and installs nothing: " + status + " / " + note,
                    retried != null && !retried.Accepted && !PackImport.CanInstall(retried, true) && !PackImport.OffersRecovery(retried, recovering)
                    && note == PackImport.RecoveryRefusedNote && note.IndexOf("Install pack", StringComparison.Ordinal) < 0
                    && status.StartsWith("Pack 'Stubborn Pack' not accepted: ", StringComparison.Ordinal)
                    && status.EndsWith("Recovery did not lift this refusal. ", StringComparison.Ordinal)
                    && status.IndexOf("Converted with recovery", StringComparison.Ordinal) < 0);
            }
            catch (Exception ex) { probe.Check("the refused-recovery checks ran without an exception: " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>A plain 8-bit mono PCM WAVE of <paramref name="frames"/> frames of a square wave.</summary>
        private static byte[] Wave8BitMono(int rate, int frames)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' }); w.Write(36 + frames);
                w.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E', (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
                w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate); w.Write((short)1); w.Write((short)8);
                w.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' }); w.Write(frames);
                for (int i = 0; i < frames; i++) w.Write((byte)((i / 20) % 2 == 0 ? 0xC0 : 0x40));
                w.Flush();
                return ms.ToArray();
            }
        }

        // ---- options: main required, roles defaulted, source-hidden kept, startup only when chosen ----

        private static void CheckOptions(SelfTestProbe probe)
        {
            string[] keys = { "Egg (2)", "Alpha", ".Helper", "unused" };
            List<PackMemberChoice> rows = PackImport.DefaultChoices(keys, "Alpha");
            Func<List<PackMemberChoice>, string, PackMemberChoice> row = delegate (List<PackMemberChoice> list, string key)
            {
                return list.FirstOrDefault(r => r.Key == key);
            };
            probe.Check("WITNESS the pack dialog lists every member in the converter's order: " + string.Join(", ", rows.Select(r => r.Key)),
                rows.Select(r => r.Key).SequenceEqual(new[] { ".Helper", "Alpha", "Egg (2)", "unused" }));
            probe.Check("pack options: the highlighted skin is the main member, and visible",
                row(rows, "Alpha") != null && row(rows, "Alpha").Role == "main" && !row(rows, "Alpha").Hidden);
            probe.Check("pack options: every other member defaults to a visible form, nothing guessed from its name",
                row(rows, "Egg (2)") != null && row(rows, "Egg (2)").Role == "form" && !row(rows, "Egg (2)").Hidden);
            probe.Check("pack options: a member the source chooser hides keeps the source's default, a hidden helper",
                row(rows, ".Helper") != null && row(rows, ".Helper").Role == "helper" && row(rows, ".Helper").Hidden
                && row(rows, "unused") != null && row(rows, "unused").Role == "helper" && row(rows, "unused").Hidden);
            probe.Check("WITNESS changing a role resets Hidden to the converter's default: an egg hides, a form shows",
                PackImport.DefaultHidden("Egg (2)", "egg") && !PackImport.DefaultHidden("Egg (2)", "form")
                && PackImport.DefaultHidden(".Helper", "form") && !PackImport.DefaultHidden(".Main", "main"));

            string refusal;
            PackConversionOptions options = PackImport.SelectPackOptions(rows, "Alpha", null, null, out refusal);
            probe.Check("pack options: every member is sent with an explicit role and visibility (" + (refusal ?? "built") + ")",
                options != null && options.MainMember == "Alpha" && options.Members.Count == 4
                && options.Members.Values.All(m => m.Role != null && m.Hidden.HasValue)
                && options.Members["Alpha"].Role == "main" && options.Members["Alpha"].Hidden == false);
            PackConversionOptions behaviourOnly = PackImport.SelectPackOptions(rows, "Alpha", null, "Hatch", out refusal);
            probe.Check("pack options: no startup is written when none was chosen, even with a behaviour typed",
                options != null && options.Startup == null && behaviourOnly != null && behaviourOnly.Startup == null);
            PackConversionOptions started = PackImport.SelectPackOptions(rows, "Alpha", "Egg (2)", "  Hatch ", out refusal);
            probe.Check("pack options: the startup is written when the author chose one, behaviour trimmed (" + (refusal ?? "built") + ")",
                started != null && started.Startup != null && started.Startup.Member == "Egg (2)" && started.Startup.Behaviour == "Hatch");
            PackConversionOptions noBehaviour = PackImport.SelectPackOptions(rows, "Alpha", "Egg (2)", " ", out refusal);
            probe.Check("WITNESS a starting member with no behaviour is refused by name: " + refusal,
                noBehaviour == null && refusal != null && refusal.IndexOf("'Egg (2)'", StringComparison.Ordinal) >= 0);

            string noMain, unknownMain;
            PackConversionOptions none = PackImport.SelectPackOptions(rows, "", null, null, out noMain);
            PackConversionOptions unknown = PackImport.SelectPackOptions(rows, "Gamma", null, null, out unknownMain);
            probe.Check("pack options: a main member is required, and must be one of the pack's image sets: " + noMain + " / " + unknownMain,
                none == null && unknown == null && !string.IsNullOrEmpty(noMain) && !string.IsNullOrEmpty(unknownMain));

            List<PackMemberChoice> hiddenMain = PackImport.DefaultChoices(keys, "Alpha");
            row(hiddenMain, "Alpha").Hidden = true;
            string hiddenRefusal;
            PackConversionOptions refused = PackImport.SelectPackOptions(hiddenMain, "Alpha", null, null, out hiddenRefusal);
            probe.Check("pack options: a main member marked hidden is refused before the converter is called: " + hiddenRefusal,
                refused == null && hiddenRefusal != null && hiddenRefusal.IndexOf("cannot be hidden", StringComparison.Ordinal) >= 0);

            List<PackMemberChoice> dotted = PackImport.DefaultChoices(new[] { ".Alpha", "Beta" }, ".Alpha");
            PackConversionOptions dottedOptions = PackImport.SelectPackOptions(dotted, ".Alpha", null, null, out refusal);
            probe.Check("pack options: a main member the source chooser would hide is sent explicitly visible (review M2)",
                dottedOptions != null && dottedOptions.Members[".Alpha"].Hidden == false && dottedOptions.Members[".Alpha"].Role == "main");

            List<PackMemberChoice> twoMains = PackImport.DefaultChoices(keys, "Alpha");
            row(twoMains, "Egg (2)").Role = "main";
            probe.Check("WITNESS a second member given the main role is refused",
                PackImport.SelectPackOptions(twoMains, "Alpha", null, null, out refusal) == null && refusal != null);
        }

        // ---- the guard around the converter: a hidden main and an exception are refusals ----

        private static void CheckGuard(SelfTestProbe probe)
        {
            int calls = 0;
            Func<string, PackConversionOptions, PackConversionResult> counting = delegate (string root, PackConversionOptions o)
            {
                calls++;
                return null;
            };
            Func<bool?, PackConversionOptions> withMain = delegate (bool? hidden)
            {
                return new PackConversionOptions
                {
                    MainMember = "Alpha",
                    Members = new Dictionary<string, PackMemberOptions>(StringComparer.Ordinal)
                    {
                        { "Alpha", new PackMemberOptions { Role = "main", Hidden = hidden } },
                    },
                };
            };

            string refusal;
            PackConversionResult result = PackImport.ConvertGuarded("R", withMain(true), counting, out refusal);
            probe.Check("the converter guard refuses a hidden main member without calling the converter (calls " + calls + ")",
                result == null && calls == 0 && refusal != null && refusal.IndexOf("cannot be hidden", StringComparison.Ordinal) >= 0);
            calls = 0;
            result = PackImport.ConvertGuarded("R", withMain(null), counting, out refusal);
            probe.Check("the converter guard refuses a main member whose visibility is left to the converter to guess (calls " + calls + ")",
                result == null && calls == 0 && refusal != null);
            calls = 0;
            result = PackImport.ConvertGuarded("R", withMain(false), counting, out refusal);
            probe.Check("WITNESS a visible main member reaches the converter exactly once (calls " + calls + ")",
                calls == 1 && refusal != null && refusal.IndexOf("no result", StringComparison.Ordinal) >= 0);

            // Review M1: ConvertPack threw InvalidDataException for a root with no img folder. Driven with a converter
            // that throws, so the check holds whether or not the converter lane's fix has landed.
            string thrownRefusal = null, escaped = null;
            try
            {
                result = PackImport.ConvertGuarded("R", withMain(false),
                    delegate (string root, PackConversionOptions o) { throw new InvalidDataException("Tick pack needs an img directory."); },
                    out thrownRefusal);
            }
            catch (Exception ex) { escaped = ex.GetType().Name; result = null; }
            probe.Check("a converter that throws is reported as a refusal, not an exception: " + (escaped ?? thrownRefusal),
                escaped == null && result == null && thrownRefusal != null
                && thrownRefusal.IndexOf("Tick pack needs an img directory.", StringComparison.Ordinal) >= 0);
        }

        // ---- installed ids: safe for every key the host accepts, unique ----

        private static void CheckIds(SelfTestProbe probe)
        {
            string longKey = new string('L', 255);
            string longSibling = new string('L', 254) + "M";
            string[] keys = { "A+B", "AB", "Egg (2)", longKey, longSibling, "日本", "+++" };
            Dictionary<string, string> ids = PackImport.PackInstallIds("My Pack", keys, new[] { "MY-PACK-EGG-2" });
            List<string> all = keys.Select(k => ids.ContainsKey(k) ? ids[k] : "").ToList();
            probe.Check("every installed id meets the host's id rule (1-64 characters, letters, digits, '.', '_', '-', alphanumeric ends, no device name): "
                        + string.Join(" ", all),
                all.All(id => HostIdPattern.IsMatch(id) && !PackImport.IsDeviceName(id)));
            probe.Check("installed ids are unique within the pack and against the installed companions, ignoring case: " + string.Join(" ", all),
                all.Distinct(StringComparer.OrdinalIgnoreCase).Count() == keys.Length
                && !all.Contains("my-pack-egg-2", StringComparer.OrdinalIgnoreCase));
            probe.Check("WITNESS the ids are the studio's slug of title and key, suffixed only on a clash: "
                        + ids["A+B"] + " " + ids["AB"] + " " + ids["Egg (2)"],
                ids["A+B"] == "my-pack-ab" && ids["AB"] == "my-pack-ab-2" && ids["Egg (2)"] == "my-pack-egg-2-2"
                && ids[longKey].Length == 64 && ids[longSibling].Length <= 64);
            Dictionary<string, string> device = PackImport.PackInstallIds("", new[] { "CON", "lpt1" }, null);
            probe.Check("a key that slugs to a Windows device name is never an id: " + device["CON"] + " " + device["lpt1"],
                device["CON"] == "con-2" && device["lpt1"] == "lpt1-2");
        }

        // ---- the real converter on a synthetic pack, the install gate and a partial failure ----

        private static void CheckWithSyntheticPack(SelfTestProbe probe)
        {
            string scratch = Path.Combine(Path.GetTempPath(), "dp-petstudio-pack-" + Guid.NewGuid().ToString("N"));
            try
            {
                string packRoot = Path.Combine(scratch, "Synthetic Pack");
                WriteMember(packRoot, "Alpha", null);
                WriteMember(packRoot, "Egg (2)", "Alpha");
                WriteMember(packRoot, ".Helper", null);

                var alpha = new DetectedSkin { Name = "Alpha", ImgDir = Path.Combine(packRoot, "img", "Alpha") + Path.DirectorySeparatorChar };
                List<string> keys = PackImport.ListMemberKeys(packRoot);
                probe.Check("WITNESS the pack root and member key come from the skin's own folders: " + PackImport.PackRootOf(alpha) + " | " + string.Join(", ", keys),
                    string.Equals(PackImport.PackRootOf(alpha), packRoot, StringComparison.OrdinalIgnoreCase)
                    && PackImport.MemberKeyOf(alpha) == "Alpha" && keys.SequenceEqual(new[] { ".Helper", "Alpha", "Egg (2)" }));
                probe.Check("WITNESS a skin whose sprites are not under an img folder has no pack root",
                    PackImport.PackRootOf(new DetectedSkin { ImgDir = packRoot }) == null);
                probe.Check("WITNESS the pack title is the pack folder's name, or the author's when the pack is the import root itself",
                    PackImport.PackTitle(packRoot, scratch, "archive") == "Synthetic Pack"
                    && PackImport.PackTitle(packRoot, packRoot, "archive") == "archive");

                List<PackMemberChoice> rows = PackImport.DefaultChoices(keys, "Alpha");
                PackMemberChoice egg = rows.First(r => r.Key == "Egg (2)");
                egg.Role = "egg";
                egg.Hidden = PackImport.DefaultHidden(egg.Key, egg.Role);
                string refusal;
                PackConversionOptions options = PackImport.SelectPackOptions(rows, "Alpha", "Egg (2)", "Hatch", out refusal);
                PackConversionResult accepted = options == null ? null
                    : PackImport.ConvertGuarded(packRoot, options, PackImport.ConvertWithEngine, out refusal);
                bool ok = accepted != null && accepted.Accepted && accepted.Members.Count == 3;
                probe.Check("WITNESS the synthetic three-member pack converts and is accepted: "
                            + (accepted == null ? refusal : accepted.Accepted ? "accepted" : accepted.Error),
                    ok);
                if (!ok) return;
                PackMemberConversionResult eggResult = accepted.Members.First(m => m.SourceKey == "Egg (2)");
                probe.Check("WITNESS each document keeps its exact member key and the chosen role in its pack header",
                    eggResult.Root != null && eggResult.Root.Header.Pack.Member == "Egg (2)" && eggResult.Root.Header.Pack.Role == "egg");

                // The install gate. Options naming an image set the pack lacks make the converter refuse the PACK while
                // every member it has is still prepared: exactly the result that must install nothing.
                var unknownOption = new PackConversionOptions
                {
                    MainMember = "Alpha",
                    Members = new Dictionary<string, PackMemberOptions>(StringComparer.Ordinal)
                    {
                        { "Alpha", new PackMemberOptions { Role = "main", Hidden = false } },
                        { "Gamma", new PackMemberOptions { Role = "form", Hidden = false } },
                    },
                };
                PackConversionResult notAccepted = PackImport.ConvertGuarded(packRoot, unknownOption, PackImport.ConvertWithEngine, out refusal);
                int preparedInRefused = notAccepted == null ? 0
                    : notAccepted.Members.Count(m => m.Disposition == PackMemberDisposition.Prepared && m.EmittedXml != null);
                probe.Check("WITNESS the refused pack still carries prepared members, so only the gate stops them (" + preparedInRefused + " prepared)",
                    notAccepted != null && !notAccepted.Accepted && preparedInRefused > 0);
                var gateHost = new RecordingCompanionManager();
                PackInstallOutcome gated = PackImport.InstallPack(notAccepted, "Synthetic Pack", gateHost);
                probe.Check("the install gate: a pack the converter did not accept installs nothing (installs " + gateHost.Installs.Count + ")",
                    gateHost.Installs.Count == 0 && !gated.Complete && gated.InstalledKeys.Count == 0);
                probe.Check("Install pack is offered only for an accepted pack with a host to install into",
                    !PackImport.CanInstall(notAccepted, true) && PackImport.CanInstall(accepted, true) && !PackImport.CanInstall(accepted, false)
                    && !PackImport.CanInstall(null, true));

                var host = new RecordingCompanionManager();
                host.Installed.Add("synthetic-pack-alpha");
                PackInstallOutcome whole = PackImport.InstallPack(accepted, "Synthetic Pack", host);
                string order = string.Join(", ", host.Installs.Select(i => i.Key));
                probe.Check("an accepted pack installs every member, the main member last: " + order,
                    whole.Complete && host.Installs.Count == 3 && host.Installs[2].Key == "synthetic-pack-alpha-2"
                    && host.Installs.Take(2).All(i => i.Key != "synthetic-pack-alpha-2"));
                probe.Check("each member is installed with the converter's EmittedXml, unchanged",
                    host.Installs.Count == 3 && accepted.Members.All(m => host.Installs.Any(i => ReferenceEquals(i.Value, m.EmittedXml)
                        || string.Equals(i.Value, m.EmittedXml, StringComparison.Ordinal))));
                probe.Check("WITNESS a whole install names the main member's id: " + whole.Message,
                    whole.Message.IndexOf("'synthetic-pack-alpha-2'", StringComparison.Ordinal) >= 0);

                // A partial failure: the egg's install fails. .Helper went first, the main member was never attempted.
                var failing = new RecordingCompanionManager { FailId = "synthetic-pack-egg-2" };
                PackInstallOutcome partial = PackImport.InstallPack(accepted, "Synthetic Pack", failing);
                probe.Check("a member that fails to install stops the install and names the members already installed: " + partial.Message,
                    !partial.Complete && partial.FailedKey == "Egg (2)" && failing.Installs.Count == 1
                    && partial.InstalledKeys.SequenceEqual(new[] { ".Helper" })
                    && partial.Message.IndexOf("Already installed: '.Helper' as 'synthetic-pack-helper'", StringComparison.Ordinal) >= 0
                    && partial.Message.IndexOf("The main member was not installed", StringComparison.Ordinal) >= 0);
                var throwing = new RecordingCompanionManager { FailId = "synthetic-pack-helper", Throw = true };
                PackInstallOutcome thrown = PackImport.InstallPack(accepted, "Synthetic Pack", throwing);
                probe.Check("WITNESS an InstallType that throws is a stop with nothing installed, not an exception: " + thrown.Message,
                    !thrown.Complete && thrown.FailedKey == ".Helper" && thrown.InstalledKeys.Count == 0
                    && thrown.Message.IndexOf("Nothing was installed", StringComparison.Ordinal) >= 0);

                CheckPreviewAndReplace(probe, accepted);
                CheckRetryAndReimport(probe, accepted, packRoot, rows);
                CheckAudit1106(probe, accepted, scratch);

                probe.Check("WITNESS a refused pack with a prepared member still says one can be opened",
                    PackImport.Summary(notAccepted, "Synthetic Pack").IndexOf("A prepared member can still be opened below.", StringComparison.Ordinal) >= 0);
                probe.Check("WITNESS the pack report names the verdict and every member: " + PackImport.MemberRow(eggResult, options),
                    PackImport.Summary(accepted, "Synthetic Pack").StartsWith("✓ Pack 'Synthetic Pack': accepted, 3 member(s).", StringComparison.Ordinal)
                    && PackImport.Summary(notAccepted, "Synthetic Pack").StartsWith("✗ Pack 'Synthetic Pack': not accepted", StringComparison.Ordinal)
                    && PackImport.MemberRow(eggResult, options).StartsWith("Egg (2)   (egg, hidden)   ✓ prepared", StringComparison.Ordinal));

                // The real converter on a folder with no img folder: refused whichever way the converter says it (it threw
                // until the converter lane's fix for review M1; either way nothing escapes and nothing is accepted).
                string bare = Path.Combine(scratch, "no-img");
                Directory.CreateDirectory(bare);
                string bareRefusal = null, bareEscaped = null;
                PackConversionResult bareResult = null;
                try { bareResult = PackImport.ConvertGuarded(bare, options, PackImport.ConvertWithEngine, out bareRefusal); }
                catch (Exception ex) { bareEscaped = ex.GetType().Name; }
                probe.Check("WITNESS the real converter on a folder with no img folder ends in a refusal: "
                            + (bareEscaped ?? bareRefusal ?? (bareResult != null ? bareResult.Error : "")),
                    bareEscaped == null && (bareResult == null ? bareRefusal != null : !bareResult.Accepted));
            }
            catch (Exception ex) { probe.Check("the pack import checks ran without an exception: " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>One synthetic image set: three generated sprites and a conf the converter's literal lowering accepts.
        /// With <paramref name="transformTo"/>, the member's Hatch behaviour transforms into that member, which is what an
        /// egg must do (the converter refuses an egg with no way back).</summary>
        private static void WriteMember(string packRoot, string key, string transformTo)
        {
            string member = Path.Combine(packRoot, "img", key);
            string conf = Path.Combine(member, "conf");
            Directory.CreateDirectory(conf);
            Func<string, object[], XElement> e = delegate (string name, object[] content) { return new XElement(name, content); };
            Func<string, string, int, string, XElement> pose = delegate (string image, string anchor, int ticks, string right)
            {
                var p = new XElement("Pose", new XAttribute("Image", image), new XAttribute("ImageAnchor", anchor),
                    new XAttribute("Duration", ticks), new XAttribute("Velocity", "0,0"));
                if (right != null) p.Add(new XAttribute("ImageRight", right));
                return p;
            };
            var actions = new XElement("ActionList",
                e("Action", new object[] { new XAttribute("Name", "Composite"), new XAttribute("Type", "Sequence"),
                    new XElement("ActionReference", new XAttribute("Name", "Stand"), new XAttribute("Duration", 7)) }),
                e("Action", new object[] { new XAttribute("Name", "Stand"), new XAttribute("Type", "Stay"),
                    new XElement("Animation", pose("/p.png", "2,3", 2, "/r.png"), pose("/q.png", "-2,4", 3, null)) }));
            if (transformTo != null)
                actions.Add(e("Action", new object[] { new XAttribute("Name", "Change"), new XAttribute("Type", "Embedded"),
                    new XAttribute("Class", "com.group_finity.mascot.action.Transform"), new XAttribute("TransformMascot", transformTo),
                    new XAttribute("TransformBehavior", "Main"), new XAttribute("Duration", 2),
                    new XElement("Animation", pose("/p.png", "2,3", 2, null)) }));
            var behaviours = new XElement("BehaviorList",
                new XElement("Behavior", new XAttribute("Name", "Main"), new XAttribute("Action", "Composite"), new XAttribute("Frequency", 1)),
                new XElement("Behavior", new XAttribute("Name", "Hatch"), new XAttribute("Action", transformTo != null ? "Change" : "Stand"),
                    new XAttribute("Frequency", 0)));
            File.WriteAllText(Path.Combine(conf, "actions.xml"), new XDocument(new XElement("Mascot", actions)).ToString());
            File.WriteAllText(Path.Combine(conf, "behaviors.xml"), new XDocument(new XElement("Mascot", behaviours)).ToString());
            WriteSprite(Path.Combine(member, "p.png"), 4, 6, Color.Magenta);
            WriteSprite(Path.Combine(member, "q.png"), 7, 4, Color.Cyan);
            WriteSprite(Path.Combine(member, "r.png"), 5, 9, Color.Orange);
        }

        private static void WriteSprite(string path, int width, int height, Color color)
        {
            using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                bitmap.SetPixel(0, 0, color);
                bitmap.SetPixel(width - 1, height - 1, Color.Lime);
                bitmap.Save(path, ImageFormat.Png);
            }
        }

        /// <summary>A module-local ICompanionManager double: records every InstallType, reports a fixed installed list,
        /// and fails (or throws on) one id when told to. ModuleKit.Testing ships only the denying manager.</summary>
        private class RecordingCompanionManager : ICompanionManager
        {
            public readonly List<string> Installed = new List<string>();
            public readonly List<KeyValuePair<string, string>> Installs = new List<KeyValuePair<string, string>>();
            /// <summary>Installed types with their pack facts (host 1.10.0), listed after <see cref="Installed"/>'s bare ids.</summary>
            public readonly List<CompanionTypeInfo> InstalledInfo = new List<CompanionTypeInfo>();
            public int SinglePreviews;
            public string FailId;
            public bool Throw;

            public string CompanionsDirectory { get { return ""; } }
            /// <summary>Set: InstalledTypes throws, as a host whose library cannot be read would.</summary>
            public bool ThrowOnList;
            /// <summary>Called with each id after its write succeeded: a test changes the library between two writes.</summary>
            public Action<string> AfterInstall;
            public IReadOnlyList<CompanionTypeInfo> InstalledTypes()
            {
                if (ThrowOnList) throw new IOException("The library cannot be read.");
                return Installed.Select(id => new CompanionTypeInfo { TypeId = id, DisplayName = id }).Concat(InstalledInfo).ToList();
            }
            /// <summary>Installed ids InstalledTypes leaves out (a 257th type, a root it could not read): TryReadTypeXml
            /// resolves them by name and the create-new install refuses them, as the host's do.</summary>
            public readonly Dictionary<string, string> Unlisted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            /// <summary>Folders with no animations.xml: nothing resolves them by name, and only the create-new install
            /// refuses them.</summary>
            public readonly HashSet<string> EmptyFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            /// <summary>Set: the whole listing (<see cref="TryList"/>) fails while InstalledTypes answers what it could.</summary>
            public bool ListFails;
            public bool TryReadTypeXml(string typeId, out string animationsXml, out string error)
            {
                error = null;
                if (typeId != null && Unlisted.TryGetValue(typeId, out animationsXml)) return true;
                animationsXml = null;
                error = "not recorded";
                return false;
            }
            /// <summary>The host's whole listing (ICompanionInstallNew.TryInstalledTypes) as this double answers it.</summary>
            public bool TryList(out IReadOnlyList<CompanionTypeInfo> types, out string error)
            {
                types = null;
                error = null;
                if (ListFails) { error = "The companion library could not be listed."; return false; }
                types = InstalledTypes();
                return true;
            }
            /// <summary>The host's create-new install (ICompanionInstallNew.InstallNewType) as this double answers it.</summary>
            public bool CreateNew(string typeId, string animationsXml, out string error)
            {
                if (Unlisted.ContainsKey(typeId) || EmptyFolders.Contains(typeId)
                    || InstalledTypes().Any(t => string.Equals(t.TypeId, typeId, StringComparison.OrdinalIgnoreCase)))
                {
                    error = "'" + typeId + "' is installed already, and a new install never writes over an installed companion.";
                    return false;
                }
                return InstallType(typeId, animationsXml, out error);
            }
            public HostLibrary Library() { return new HostLibrary { List = TryList, InstallNew = CreateNew }; }
            public IReadOnlyList<CompanionCount> OnScreenMix() { return new List<CompanionCount>(); }
            public int MaxCompanions { get { return 8; } }
            public bool IsAtMax { get { return false; } }
            public bool SpawnOne(string typeId) { return false; }
            public bool RemoveOne(string typeId) { return false; }
            public bool ValidateXml(string animationsXml, out string error) { error = null; return true; }
            public ICompanionPreview SpawnPreview(string animationsXml, out string error) { SinglePreviews++; error = "not recorded"; return null; }
            public bool InstallType(string typeId, string animationsXml, out string error)
            {
                error = null;
                if (typeId == FailId)
                {
                    if (Throw) throw new IOException("The disk is full.");
                    error = "Pet file too large.";
                    return false;
                }
                Installs.Add(new KeyValuePair<string, string>(typeId, animationsXml));
                if (Unlisted.ContainsKey(typeId)) Unlisted[typeId] = animationsXml;
                // As the host does from 1.10.0: an installed pack member is listed with its header's pack facts, so a
                // later Install pack can find it. A document without a pack is listed by its id alone.
                CompanionTypeInfo facts = PackFactsOf(typeId, animationsXml);
                if (facts == null) Installed.Add(typeId);
                else
                {
                    InstalledInfo.RemoveAll(t => string.Equals(t.TypeId, typeId, StringComparison.OrdinalIgnoreCase));
                    InstalledInfo.Add(facts);
                }
                if (AfterInstall != null) AfterInstall(typeId);
                return true;
            }

            private static CompanionTypeInfo PackFactsOf(string typeId, string xml)
            {
                try
                {
                    XElement pack = XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName == "pack"
                        && e.Parent != null && e.Parent.Name.LocalName == "header");
                    if (pack == null) return null;
                    // The display name from the header's petname, as the host's listing reads it (CompanionCatalog
                    // HeaderNameFromText), so two copies of one main member read the same name here as in Options, Companions.
                    XElement petname = pack.Parent.Elements().FirstOrDefault(e => e.Name.LocalName == "petname");
                    return new CompanionTypeInfo
                    {
                        TypeId = typeId, DisplayName = petname != null && !string.IsNullOrWhiteSpace(petname.Value) ? petname.Value : typeId,
                        PackId = (string)pack.Attribute("id"), PackMember = (string)pack.Attribute("member"),
                        PackRole = (string)pack.Attribute("role"), PackHidden = (string)pack.Attribute("hidden") == "true",
                    };
                }
                catch (Exception) { return null; }
            }
            public bool UninstallType(string typeId, out string error) { error = null; return Installed.Remove(typeId); }
        }

        /// <summary>The recording manager plus the host's pack preview (ICompanionPackPreview, 1.10.0): records the members
        /// and main key it is handed and answers a handle that records its removal.</summary>
        private sealed class RecordingPackPreviewManager : RecordingCompanionManager, ICompanionPackPreview
        {
            public Dictionary<string, string> PreviewedMembers;
            public string PreviewedMain;
            public int PackPreviews;

            public ICompanionPreview SpawnPackPreview(IReadOnlyDictionary<string, string> memberXmlByKey, string mainKey, out string error)
            {
                error = null;
                PackPreviews++;
                PreviewedMembers = memberXmlByKey == null ? null : memberXmlByKey.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                PreviewedMain = mainKey;
                return new RecordedPreview();
            }
        }

        private sealed class RecordedPreview : ICompanionPreview
        {
            public bool Removed;
            public ICompanion Pet { get { return null; } }
            public bool IsAlive { get { return !Removed; } }
            public void Remove() { Removed = true; }
            public void Dispose() { Remove(); }
        }

        // ---- a retry after a partial install, and a re-import with a changed role, replace rather than duplicate ----

        /// <summary>The review of Studio's pack import (items 2 and 3): a retry after a partial failure, and a re-import
        /// that changed a member's role and visibility, REPLACE the earlier install under the same ids with the new
        /// choices; and a partial install's message names only what Add a companion really lists, the visible members.
        /// The recording manager lists what it installed with the header's pack facts, as the host does.</summary>
        private static void CheckRetryAndReimport(SelfTestProbe probe, PackConversionResult accepted, string packRoot,
            List<PackMemberChoice> rows)
        {
            var host = new RecordingCompanionManager { FailId = "synthetic-pack-egg-2" };
            PackInstallOutcome partial = PackImport.InstallPack(accepted, "Synthetic Pack", host);
            probe.Check("a partial install of hidden members says Add a companion lists none of them: " + partial.Message,
                !partial.Complete
                && partial.Message.IndexOf("every member above is hidden, so Add a companion lists none of them yet", StringComparison.Ordinal) >= 0
                && partial.Message.IndexOf("cannot be added yet", StringComparison.Ordinal) < 0);
            host.FailId = null;
            Dictionary<string, string> prior = PackImport.PriorInstall(host, accepted.PackId);
            PackInstallOutcome retry = PackImport.InstallPack(accepted, "Synthetic Pack", host, prior.Count > 0 ? prior : null);
            List<string> retryIds = host.Installs.Skip(1).Select(i => i.Key).ToList();
            probe.Check("a retry after a partial install replaces what went in under the same ids, no '-2' copy: "
                        + string.Join(", ", retryIds) + " / " + retry.Message,
                retry.Complete && retry.Replaced && prior.Count == 1 && prior.ContainsKey(".Helper") && prior[".Helper"] == "synthetic-pack-helper"
                && retryIds.SequenceEqual(new[] { "synthetic-pack-helper", "synthetic-pack-egg-2", "synthetic-pack-alpha" })
                && retry.Message.IndexOf("1 member(s) written again under the ids they had, 2 new member(s) added", StringComparison.Ordinal) >= 0);

            // The same source with the egg made a visible form: the pack id is the source's, so it does not change.
            List<PackMemberChoice> formRows = rows.Select(r => new PackMemberChoice { Key = r.Key, Role = r.Role, Hidden = r.Hidden }).ToList();
            PackMemberChoice egg = formRows.First(r => r.Key == "Egg (2)");
            egg.Role = "form";
            egg.Hidden = false;
            string refusal;
            PackConversionOptions formOptions = PackImport.SelectPackOptions(formRows, "Alpha", null, null, out refusal);
            PackConversionResult reimported = formOptions == null ? null
                : PackImport.ConvertGuarded(packRoot, formOptions, PackImport.ConvertWithEngine, out refusal);
            bool ok = reimported != null && reimported.Accepted && reimported.PackId == accepted.PackId;
            probe.Check("WITNESS a re-import with a changed role keeps the pack id: "
                        + (reimported == null ? refusal : reimported.PackId + " / " + accepted.PackId), ok);
            if (!ok) return;
            int before = host.Installs.Count;
            Dictionary<string, string> again = PackImport.PriorInstall(host, reimported.PackId);
            PackInstallOutcome replaced = PackImport.InstallPack(reimported, "Synthetic Pack", host, again.Count > 0 ? again : null);
            List<string> againIds = host.Installs.Skip(before).Select(i => i.Key).ToList();
            CompanionTypeInfo eggNow = host.InstalledTypes().FirstOrDefault(t => t.TypeId == "synthetic-pack-egg-2");
            probe.Check("a re-import with a changed role replaces the install under the same ids, with the new role: "
                        + string.Join(", ", againIds) + " / " + (eggNow == null ? "none" : eggNow.PackRole + (eggNow.PackHidden ? ", hidden" : "")),
                replaced.Complete && replaced.Replaced
                && againIds.SequenceEqual(new[] { "synthetic-pack-helper", "synthetic-pack-egg-2", "synthetic-pack-alpha" })
                && eggNow != null && eggNow.PackRole == "form" && !eggNow.PackHidden);

            // A partial install whose installed member is VISIBLE: Add a companion lists it on its own, and says so.
            var visible = new RecordingCompanionManager { FailId = "synthetic-pack-alpha" };
            PackInstallOutcome visiblePartial = PackImport.InstallPack(reimported, "Synthetic Pack", visible);
            probe.Check("a partial install names the visible member Add a companion lists on its own: " + visiblePartial.Message,
                !visiblePartial.Complete
                && visiblePartial.Message.IndexOf("Add a companion already lists 'Egg (2)' as 'synthetic-pack-egg-2' on its own", StringComparison.Ordinal) >= 0
                && visiblePartial.Message.IndexOf("lists '.Helper'", StringComparison.Ordinal) < 0
                && visiblePartial.Message.IndexOf("Install pack again to finish: it replaces these under the same ids.", StringComparison.Ordinal) >= 0);
        }

        // ---- the 2026-11-06 audit's Companion Studio entries (1.4.1) ----

        /// <summary>An earlier install of <paramref name="accepted"/>, every member under the id a first install gives it,
        /// with the pack facts the host reports.</summary>
        private static RecordingCompanionManager EarlierInstall(PackConversionResult accepted)
        {
            var host = new RecordingCompanionManager();
            foreach (KeyValuePair<string, string> earlier in new Dictionary<string, string>
                     { { "Alpha", "synthetic-pack-alpha" }, { "Egg (2)", "synthetic-pack-egg-2" }, { ".Helper", "synthetic-pack-helper" } })
                host.InstalledInfo.Add(new CompanionTypeInfo
                {
                    TypeId = earlier.Value, DisplayName = earlier.Key, PackId = accepted.PackId, PackMember = earlier.Key,
                    PackRole = earlier.Key == "Alpha" ? "main" : "egg", PackHidden = earlier.Key != "Alpha",
                });
            return host;
        }

        /// <summary>An installed pack of another pack id holding Alpha, .Helper and Gone under the ids
        /// <paramref name="title"/> gives them: an earlier copy of <paramref name="accepted"/> when the title is its own.</summary>
        private static RecordingCompanionManager OlderInstall(PackConversionResult accepted, string title, string olderPackId)
        {
            var host = new RecordingCompanionManager();
            foreach (string key in new[] { "Alpha", ".Helper", "Gone" })
                host.InstalledInfo.Add(new CompanionTypeInfo
                {
                    TypeId = PackImport.PackInstallIds(title, new[] { key }, new string[0])[key], DisplayName = key,
                    PackId = olderPackId, PackMember = key, PackRole = key == "Alpha" ? "main" : "helper", PackHidden = key != "Alpha",
                });
            return host;
        }

        /// <summary>
        /// N-audit-1106-309, revised by the owner to option (c) after Codex's third look (message b3048427): Install pack
        /// does not offer another pack's folders for replace or resume. An UPDATED pack (a new pack id) installs beside the earlier
        /// copy under fresh ids, asks nothing, writes none of the earlier copy's ids, and says the earlier copy stays and how
        /// to remove it. Replacing this pack's OWN earlier install (its pack id) stays, and each of its writes checks its own
        /// target first.
        /// </summary>
        private static void CheckOptionC(SelfTestProbe probe, PackConversionResult accepted)
        {
            RecordingCompanionManager older = OlderInstall(accepted, "Synthetic Pack", accepted.PackId + "-older");
            string before = string.Join(", ", older.InstalledInfo.Select(t => t.TypeId + "@" + t.PackId + "/" + t.PackMember));
            int asked = 0;
            PackInstallOutcome beside = PackImport.InstallPackAsked(accepted, "Synthetic Pack", older,
                delegate { asked++; return true; }, delegate { return accepted; });
            string written = string.Join(", ", older.Installs.Select(i => i.Key));
            string olderNow = string.Join(", ", older.InstalledInfo.Where(t => t.PackId == accepted.PackId + "-older")
                .Select(t => t.TypeId + "@" + t.PackId + "/" + t.PackMember));
            string m = beside.Message ?? "";
            probe.Check("option (c): an updated pack installs beside the earlier one under fresh ids, asks nothing, and writes none of its folders ("
                        + written + "): " + m,
                asked == 0 && beside.Complete && !beside.Replaced
                && written == "synthetic-pack-helper-2, synthetic-pack-egg-2, synthetic-pack-alpha-2" && olderNow == before);
            probe.Check("option (c): the install says the earlier copy stays installed and how to remove it: " + m,
                m.IndexOf("An earlier copy of this pack may be installed: pack " + accepted.PackId + "-older, with 'Alpha' as 'synthetic-pack-alpha', 'Gone' as 'synthetic-pack-gone', '.Helper' as 'synthetic-pack-helper'.", StringComparison.Ordinal) >= 0
                && m.IndexOf("This pack went in beside it, under other ids, so it stays installed as it was.", StringComparison.Ordinal) >= 0
                && m.IndexOf("To remove it, uninstall the card ", StringComparison.Ordinal) >= 0
                && m.IndexOf(" in Options, Companions, and delete the folders 'synthetic-pack-gone', 'synthetic-pack-helper' of its hidden members, which have no card there, from the companion library folder.", StringComparison.Ordinal) >= 0);
            // N-studio-pack-beside-cards-01: this pack's main card went in beside the earlier copy's under the same name, so
            // Options, Companions shows each card with its id, and the note names the earlier card exactly that way.
            probe.Check("beside cards: the earlier-copy note names the earlier main card as Options, Companions shows it, with its id: " + m,
                m.IndexOf("uninstall the card 'Alpha (synthetic-pack-alpha)' in Options, Companions", StringComparison.Ordinal) >= 0);
            var cards = new List<CompanionTypeInfo>
            {
                new CompanionTypeInfo { TypeId = "eSheep", DisplayName = "eSheep (default)", IsBuiltIn = true },
                new CompanionTypeInfo { TypeId = "beside-beta", DisplayName = "Beta" },
                new CompanionTypeInfo { TypeId = "beside-beta-helper", DisplayName = "Beta", PackHidden = true },
                new CompanionTypeInfo { TypeId = "beside-gamma", DisplayName = "Gamma" },
                new CompanionTypeInfo { TypeId = "beside-gamma-2", DisplayName = " gamma " },
            };
            string beta = PackImport.CardName(cards[1], cards), gamma = PackImport.CardName(cards[3], cards), sheep = PackImport.CardName(cards[0], cards);
            // Codex's review of ade70ae9: the install goes in, and only the listing read AFTER it fails. The note cannot know the
            // caption the pane shows now, so it names the earlier visible member by its id and guesses no card caption.
            RecordingCompanionManager unrefreshed = OlderInstall(accepted, "Synthetic Pack", accepted.PackId + "-older");
            unrefreshed.AfterInstall = id => { if (id == "synthetic-pack-alpha-2") unrefreshed.ThrowOnList = true; };
            PackInstallOutcome blind = PackImport.InstallPackAsked(accepted, "Synthetic Pack", unrefreshed, delegate { return true; }, delegate { return accepted; });
            string bm = blind.Message ?? "";
            probe.Check("beside cards: with no listing after the install, the note names the earlier member by its id, not a card caption: " + bm,
                blind.Complete && unrefreshed.Installs.Count == 3
                && bm.IndexOf("To remove it, uninstall the companion with id 'synthetic-pack-alpha' in Options, Companions, and delete the folders 'synthetic-pack-gone', 'synthetic-pack-helper'", StringComparison.Ordinal) >= 0
                && bm.IndexOf("uninstall the card", StringComparison.Ordinal) < 0);
            probe.Check("beside cards: WITNESS a card no other card shares a name with is named alone, as is the built-in, a hidden "
                + "member has no card to share one, and two of one name ignoring case and spaces show the id (" + beta + " / " + sheep + " / " + gamma + ")",
                beta == "Beta" && sheep == "eSheep (default)" && gamma == "Gamma (beside-gamma)");

            RecordingCompanionManager stranger = OlderInstall(accepted, "Another Title", accepted.PackId + "-other");
            PackInstallOutcome alone = PackImport.InstallPackAsked(accepted, "Synthetic Pack", stranger, delegate { return true; }, delegate { return accepted; });
            probe.Check("WITNESS option (c): a pack under another title's ids is named by no earlier-copy note: " + alone.Message,
                alone.Complete && !alone.Replaced && (alone.Message ?? "").IndexOf("earlier copy", StringComparison.Ordinal) < 0
                && stranger.Installs.Select(i => i.Key).SequenceEqual(new[] { "synthetic-pack-helper", "synthetic-pack-egg-2", "synthetic-pack-alpha" }));

            // This pack's own earlier install: its main member changes pack while the replace question is open.
            RecordingCompanionManager moved = EarlierInstall(accepted);
            PackInstallOutcome refused = PackImport.InstallPackAsked(accepted, "Synthetic Pack", moved,
                delegate
                {
                    moved.InstalledInfo.First(t => t.TypeId == "synthetic-pack-alpha").PackId = "someone-else";
                    return true;
                }, delegate { return accepted; });
            probe.Check("option (c): an id of the pack's own install that changed while the replace question was open is not overwritten (installs "
                        + moved.Installs.Count + "): " + refused.Message,
                moved.Installs.Count == 0 && !refused.Complete
                && (refused.Message ?? "").StartsWith("Nothing was installed: 'synthetic-pack-alpha' changed while the replace question was open (it was pack " + accepted.PackId + " member Alpha, it is now pack someone-else member Alpha)", StringComparison.Ordinal));
            RecordingCompanionManager steady = EarlierInstall(accepted);
            PackInstallOutcome kept = PackImport.InstallPackAsked(accepted, "Synthetic Pack", steady, delegate { return true; }, delegate { return accepted; });
            probe.Check("WITNESS option (c): with every id of the pack's own install unchanged the replace goes ahead: " + kept.Message,
                kept.Complete && kept.Replaced && steady.Installs.Count == 3);

            CheckPerWriteOwners(probe, accepted);
            CheckCreateNew(probe, accepted);
        }

        /// <summary>
        /// Codex's re-review of 309 (message ba2424f7, P1 3), kept under option (c): each write checks its own target
        /// immediately before it, and a listing that cannot be read writes nothing. The order is .Helper, Egg (2), then Alpha.
        /// </summary>
        private static void CheckPerWriteOwners(SelfTestProbe probe, PackConversionResult accepted)
        {
            // A replace of the pack's own install whose main member changes pack AFTER the first helper was written: the
            // earlier writes stand, Alpha is not written, and the message names exactly what went in.
            RecordingCompanionManager later = EarlierInstall(accepted);
            later.AfterInstall = id =>
            {
                if (id == "synthetic-pack-helper") later.InstalledInfo.First(t => t.TypeId == "synthetic-pack-alpha").PackId = "someone-else";
            };
            PackInstallOutcome stopped = PackImport.InstallPackAsked(accepted, "Synthetic Pack", later, delegate { return true; }, delegate { return accepted; });
            string written = string.Join(", ", later.Installs.Select(i => i.Key));
            probe.Check("per-write: a main member that changed owner after the first helper was written is not overwritten, and the stop names what went in ("
                        + written + "): " + stopped.Message,
                !stopped.Complete && written == "synthetic-pack-helper, synthetic-pack-egg-2"
                && (stopped.Message ?? "").StartsWith("Stopped before writing 'Alpha' as 'synthetic-pack-alpha': 'synthetic-pack-alpha' is no longer what Install pack showed (it was pack " + accepted.PackId + " member Alpha, it is now pack someone-else member Alpha).", StringComparison.Ordinal)
                && (stopped.Message ?? "").IndexOf("Written before the stop: '.Helper' as 'synthetic-pack-helper', 'Egg (2)' as 'synthetic-pack-egg-2'.", StringComparison.Ordinal) >= 0);

            // A fresh install whose next fresh id is taken by someone else after an earlier write: its vacancy is checked too.
            var taken = new RecordingCompanionManager();
            taken.AfterInstall = id =>
            {
                if (id == "synthetic-pack-helper")
                    taken.InstalledInfo.Add(new CompanionTypeInfo { TypeId = "synthetic-pack-egg-2", DisplayName = "x", PackId = "elsewhere", PackMember = "X" });
            };
            PackInstallOutcome vacancy = PackImport.InstallPackAsked(accepted, "Synthetic Pack", taken, delegate { return true; }, delegate { return accepted; });
            probe.Check("per-write: a fresh id taken after an earlier write is not overwritten: " + vacancy.Message,
                !vacancy.Complete && taken.Installs.Count == 1
                && (vacancy.Message ?? "").StartsWith("Stopped before writing 'Egg (2)' as 'synthetic-pack-egg-2': 'synthetic-pack-egg-2' is no longer what Install pack showed (it was not installed", StringComparison.Ordinal));

            // A listing that cannot be read: refused before anything, and, failing after a write, stopped before the next.
            var unread = new RecordingCompanionManager { ThrowOnList = true };
            PackInstallOutcome refused = PackImport.InstallPackAsked(accepted, "Synthetic Pack", unread, delegate { return true; }, delegate { return accepted; });
            var lost = new RecordingCompanionManager();
            lost.AfterInstall = id => { lost.ThrowOnList = true; };
            PackInstallOutcome midway = PackImport.InstallPackAsked(accepted, "Synthetic Pack", lost, delegate { return true; }, delegate { return accepted; });
            probe.Check("per-write: a listing that cannot be read writes nothing, and failing after a write stops before the next ("
                        + unread.Installs.Count + ", " + lost.Installs.Count + "): " + refused.Message + " / " + midway.Message,
                unread.Installs.Count == 0 && refused.Message == PackImport.ListingUnavailable
                && lost.Installs.Count == 1 && !midway.Complete
                && (midway.Message ?? "").StartsWith("Stopped before writing 'Egg (2)' as 'synthetic-pack-egg-2': the installed companions could not be listed", StringComparison.Ordinal));
        }

        /// <summary>
        /// Codex's third look at N-audit-1106-309 (message b3048427, P1 3): no list proves an id free. A fresh id the list
        /// leaves out (a 257th type, a root the host could not read) is asked of the host by name and passed over when the
        /// host can read it (narrowing that case, not closing it: N-studio-pack-conditional-write-01), and a
        /// fresh write goes through the host's create-new install when it offers one (ICompanionInstallNew, through
        /// <see cref="HostLibrary"/>), which refuses an id installed in any form. A whole listing that fails stops the install.
        /// </summary>
        private static void CheckCreateNew(SelfTestProbe probe, PackConversionResult accepted)
        {
            // An installed 'synthetic-pack-alpha' that InstalledTypes leaves out, as the 257th type is left out.
            Func<RecordingCompanionManager> hiding = () =>
            {
                var h = new RecordingCompanionManager();
                h.Unlisted["synthetic-pack-alpha"] = "<unlisted/>";
                return h;
            };
            RecordingCompanionManager offered = hiding(), plain = hiding();
            PackInstallOutcome withHost = PackImport.InstallPackAsked(accepted, "Synthetic Pack", offered, delegate { return true; }, delegate { return accepted; }, offered.Library());
            PackInstallOutcome withoutHost = PackImport.InstallPackAsked(accepted, "Synthetic Pack", plain, delegate { return true; }, delegate { return accepted; }, null);
            string offeredIds = string.Join(", ", offered.Installs.Select(i => i.Key)), plainIds = string.Join(", ", plain.Installs.Select(i => i.Key));
            probe.Check("create-new: an installed id no list shows is passed over by name and not overwritten, with the host's create-new and without it ("
                        + offeredIds + " / " + plainIds + "): " + withHost.Message,
                withHost.Complete && withoutHost.Complete
                && offeredIds == "synthetic-pack-helper, synthetic-pack-egg-2, synthetic-pack-alpha-2" && plainIds == offeredIds
                && offered.Unlisted["synthetic-pack-alpha"] == "<unlisted/>" && plain.Unlisted["synthetic-pack-alpha"] == "<unlisted/>");

            // A folder with no animations.xml under a fresh id: nothing resolves it by name, and only the host's create-new
            // install refuses it.
            var hollow = new RecordingCompanionManager();
            hollow.EmptyFolders.Add("synthetic-pack-alpha");
            PackInstallOutcome refused = PackImport.InstallPackAsked(accepted, "Synthetic Pack", hollow, delegate { return true; }, delegate { return accepted; }, hollow.Library());
            probe.Check("create-new: a fresh write goes through the host's create-new install, which refuses an id whose folder exists ("
                        + string.Join(", ", hollow.Installs.Select(i => i.Key)) + "): " + refused.Message,
                !refused.Complete && refused.FailedKey == "Alpha" && !hollow.Installs.Any(i => i.Key == "synthetic-pack-alpha")
                && (refused.Message ?? "").IndexOf("'synthetic-pack-alpha' is installed already", StringComparison.Ordinal) >= 0);

            // The host's whole listing fails (a root it could not read) while the plain list answers what it could.
            var partial = new RecordingCompanionManager { ListFails = true };
            PackInstallOutcome stopped = PackImport.InstallPackAsked(accepted, "Synthetic Pack", partial, delegate { return true; }, delegate { return accepted; }, partial.Library());
            probe.Check("create-new: a whole listing that fails stops the install although the plain list answers (installs "
                        + partial.Installs.Count + "): " + stopped.Message,
                partial.Installs.Count == 0 && stopped.Message == PackImport.ListingUnavailable);

            CheckHostLibraryBinding(probe);
        }

        /// <summary>HostLibrary.Of binds a host object that implements ICompanionInstallNew and answers null for one that
        /// does not. The host object is a DispatchProxy built at run time, so no type in this assembly implements the
        /// interface (which would fail the assembly's load on an older host).</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void CheckHostLibraryBinding(SelfTestProbe probe)
        {
            ICompanionInstallNew proxy = System.Reflection.DispatchProxy.Create<ICompanionInstallNew, InstallNewProxy>();
            var calls = new List<string>();
            ((InstallNewProxy)(object)proxy).Handler = (name, args) =>
            {
                calls.Add(name);
                if (name == "InstallNewType") { args[2] = "refused by the proxy"; return false; }
                args[0] = new List<CompanionTypeInfo>();
                args[1] = null;
                return true;
            };
            HostLibrary bound = HostLibrary.Of(proxy);
            string error = null;
            IReadOnlyList<CompanionTypeInfo> types = null;
            string listError;
            bool created = bound != null && bound.InstallNew != null && bound.InstallNew("x", "<xml/>", out error);
            bool listed = bound != null && bound.List != null && bound.List(out types, out listError);
            probe.Check("create-new: HostLibrary binds a host that offers ICompanionInstallNew, calls reach it with their out values, and a host without it binds nothing ("
                        + string.Join(", ", calls) + ")",
                bound != null && !created && error == "refused by the proxy" && listed && types != null
                && calls.SequenceEqual(new[] { "InstallNewType", "TryInstalledTypes" })
                && HostLibrary.Of(new RecordingCompanionManager()) == null && HostLibrary.Of(null) == null);
        }

        /// <summary>The run-time stand-in for a host offering ICompanionInstallNew (see <see cref="CheckHostLibraryBinding"/>).</summary>
        public class InstallNewProxy : System.Reflection.DispatchProxy
        {
            public Func<string, object[], object> Handler;
            protected override object Invoke(System.Reflection.MethodInfo targetMethod, object[] args)
            {
                return Handler(targetMethod.Name, args);
            }
        }

        private static void CheckAudit1106(SelfTestProbe probe, PackConversionResult accepted, string scratch)
        {
            // N-audit-1106-047: a pack import lands under the modal replace question. The window's click captured the pack
            // it showed; another pack (another id, the same member keys) is on screen when the author answers yes.
            var other = new PackConversionResult(accepted.PackId + "-other", accepted.MainMember, accepted.Members,
                new string[0], new string[0]);
            var swapped = EarlierInstall(accepted);
            PackConversionResult shown = accepted;
            int asked = 0;
            PackInstallOutcome underQuestion = PackImport.InstallPackAsked(accepted, "Synthetic Pack", swapped,
                delegate { asked++; shown = other; return true; }, delegate { return shown; });
            probe.Check("audit-1106-047: a pack that landed under the replace question installs nothing (installs " + swapped.Installs.Count +
                        ", asked " + asked + "): " + underQuestion.Message,
                asked == 1 && swapped.Installs.Count == 0 && !underQuestion.Complete && underQuestion.Message == PackImport.PackChangedUnderQuestion);
            var same = EarlierInstall(accepted);
            PackInstallOutcome answered = PackImport.InstallPackAsked(accepted, "Synthetic Pack", same,
                delegate { return true; }, delegate { return accepted; });
            probe.Check("WITNESS audit-1106-047: with the same pack still shown, a yes replaces it under its own ids: " +
                        string.Join(", ", same.Installs.Select(i => i.Key)),
                answered.Complete && answered.Replaced && same.Installs.Count == 3 && same.Installs[2].Key == "synthetic-pack-alpha");
            var declined = EarlierInstall(accepted);
            PackInstallOutcome no = PackImport.InstallPackAsked(accepted, "Synthetic Pack", declined,
                delegate { return false; }, delegate { return accepted; });
            probe.Check("WITNESS audit-1106-047: a no installs nothing and says so",
                declined.Installs.Count == 0 && no.Message.StartsWith("Install pack cancelled", StringComparison.Ordinal));

            CheckOptionC(probe, accepted);

            // N-audit-1106-310: a REPLACE that stops part way. Order is .Helper, Egg (2), then the main member; the egg fails.
            var stopping = EarlierInstall(accepted);
            stopping.FailId = "synthetic-pack-egg-2";
            Dictionary<string, string> prior = PackImport.PriorInstall(stopping, accepted.PackId);
            PackInstallOutcome stopped = PackImport.InstallPack(accepted, "Synthetic Pack", stopping, prior);
            string m = stopped.Message ?? "";
            probe.Check("audit-1106-310: a replace that stops says the earlier install's main member and the rest are still installed: " + m,
                !stopped.Complete && prior.Count == 3
                && m.StartsWith("Stopped replacing the installed pack at 'Egg (2)' (as 'synthetic-pack-egg-2'): Pet file too large.", StringComparison.Ordinal)
                && m.IndexOf("Written now: '.Helper' as 'synthetic-pack-helper'.", StringComparison.Ordinal) >= 0
                && m.IndexOf("Still as the earlier install left them: 'Alpha' as 'synthetic-pack-alpha', 'Egg (2)' as 'synthetic-pack-egg-2'.", StringComparison.Ordinal) >= 0
                && m.IndexOf("The main member was not installed", StringComparison.Ordinal) < 0
                && m.IndexOf("without the rest of the pack", StringComparison.Ordinal) < 0);

            // N-shimeji-1106-14: a refused pack whose first error is the picked member's says that error once.
            const string betaError = "Beta: the actions document is not well-formed.";
            var beta = new PackMemberConversionResult("Beta", null, null, null, null, null, false, false, betaError);
            var gamma = new PackMemberConversionResult("Gamma", null, null, null, null, null, false, false, "Gamma: no sprites.");
            var refused = new PackConversionResult(null, "Beta", new[] { beta, gamma },
                new[] { "Image set 'Beta': " + betaError, "Image set 'Gamma': Gamma: no sprites." }, new string[0]);
            string betaStatus = PackImport.RefusedMemberStatus(refused, null, "Refused Pack", beta);
            int said = Regex.Matches(betaStatus, Regex.Escape("the actions document is not well-formed")).Count;
            probe.Check("shimeji-1106-14: a refused member's error is said once in the status bar (" + said + "): " + betaStatus,
                said == 1 && betaStatus.IndexOf("'Beta' was refused. It has no document to open", StringComparison.Ordinal) >= 0);
            string gammaStatus = PackImport.RefusedMemberStatus(refused, null, "Refused Pack", gamma);
            probe.Check("WITNESS shimeji-1106-14: another member's error, not the pack's first, is still named: " + gammaStatus,
                gammaStatus.IndexOf("'Gamma' was refused (Gamma: no sprites). It has no document to open", StringComparison.Ordinal) >= 0);

            // N-audit-1106-312: the rule the zip import uses to withdraw "Import with recovery" before deleting a tree.
            string tree = Path.Combine(scratch, "petstudio-shimeji-tree");
            probe.Check("audit-1106-312: a pack root inside the extraction tree lives under it, a sibling sharing its prefix does not",
                PackImport.LivesUnder(Path.Combine(tree, "Pack"), tree) && PackImport.LivesUnder(tree, tree + Path.DirectorySeparatorChar)
                && !PackImport.LivesUnder(tree + "2", tree) && !PackImport.LivesUnder(null, tree) && !PackImport.LivesUnder(tree, null));
        }

        // ---- Preview pack hands the host every member; Install pack replaces an earlier install of the same pack ----

        private static void CheckPreviewAndReplace(SelfTestProbe probe, PackConversionResult accepted)
        {
            var host = new RecordingPackPreviewManager();
            string error;
            ICompanionPreview preview = PackImport.PreviewPack(accepted, host, out error);
            Dictionary<string, string> sent = host.PreviewedMembers ?? new Dictionary<string, string>();
            probe.Check("Preview pack hands the host's pack preview every prepared member by its exact key, and the main member's key: "
                        + string.Join(", ", sent.Keys.OrderBy(k => k, StringComparer.Ordinal)) + " / " + host.PreviewedMain,
                preview != null && host.PackPreviews == 1 && host.SinglePreviews == 0 && host.PreviewedMain == accepted.MainMember
                && sent.Count == accepted.Members.Count
                && accepted.Members.All(m => sent.ContainsKey(m.SourceKey) && string.Equals(sent[m.SourceKey], m.EmittedXml, StringComparison.Ordinal)));
            string oldHostError;
            ICompanionPreview none = PackImport.PreviewPack(accepted, new RecordingCompanionManager(), out oldHostError);
            probe.Check("WITNESS a host without the pack preview is a refusal with a reason, not a single-member fallback: " + oldHostError,
                none == null && oldHostError != null && oldHostError.IndexOf("1.10.0", StringComparison.Ordinal) >= 0);

            // The same pack installed before (its ids from an earlier install, its pack facts as the host reports them).
            var prior = new RecordingPackPreviewManager();
            prior.Installed.Add("synthetic-pack-alpha-9");   // an unrelated companion that is not a member of this pack
            foreach (KeyValuePair<string, string> earlier in new Dictionary<string, string>
                     { { "Alpha", "synthetic-pack-alpha" }, { "Egg (2)", "synthetic-pack-egg-2" }, { ".Helper", "synthetic-pack-helper" } })
            {
                prior.InstalledInfo.Add(new CompanionTypeInfo
                {
                    TypeId = earlier.Value, DisplayName = earlier.Key, PackId = accepted.PackId, PackMember = earlier.Key,
                    PackRole = earlier.Key == "Alpha" ? "main" : "egg", PackHidden = earlier.Key != "Alpha",
                });
            }
            Dictionary<string, string> found = PackImport.PriorInstall(prior, accepted.PackId);
            probe.Check("Install pack finds an earlier install of the same pack by the host's pack id and member keys: "
                        + string.Join(", ", found.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value)),
                found.Count == 3 && found["Alpha"] == "synthetic-pack-alpha" && found["Egg (2)"] == "synthetic-pack-egg-2"
                && found[".Helper"] == "synthetic-pack-helper");
            PackInstallOutcome replaced = PackImport.InstallPack(accepted, "Synthetic Pack", prior, found);
            string written = string.Join(", ", prior.Installs.Select(i => i.Key));
            probe.Check("Install pack over an installed same-id pack replaces it under the same ids, no '-2' copy: " + written,
                replaced.Complete && replaced.Replaced && prior.Installs.Count == 3
                && prior.Installs.Select(i => i.Key).OrderBy(k => k, StringComparer.Ordinal)
                    .SequenceEqual(new[] { "synthetic-pack-alpha", "synthetic-pack-egg-2", "synthetic-pack-helper" })
                && prior.Installs[2].Key == "synthetic-pack-alpha");
            probe.Check("a replace says it replaced, naming the main member's id: " + replaced.Message,
                replaced.Message.StartsWith("Replaced the installed pack: 3 member(s) written again under the ids they had.", StringComparison.Ordinal)
                && replaced.Message.IndexOf("'synthetic-pack-alpha'", StringComparison.Ordinal) >= 0);

            // An earlier install missing members, beside another pack holding one of this pack's keys: each missing member
            // gets a fresh id, and the other pack's member is neither replaced nor written. (The 'Gone' member and the
            // "no longer in this pack" sentence went with option (c): a same pack id has the same members, N-audit-1106-309.)
            var partial = new RecordingPackPreviewManager();
            partial.InstalledInfo.Add(new CompanionTypeInfo { TypeId = "synthetic-pack-alpha", PackId = accepted.PackId, PackMember = "Alpha", PackRole = "main" });
            partial.InstalledInfo.Add(new CompanionTypeInfo { TypeId = "other-pack-helper", PackId = "shimeji-otherpack", PackMember = ".Helper", PackRole = "helper" });
            Dictionary<string, string> partialPrior = PackImport.PriorInstall(partial, accepted.PackId);
            PackInstallOutcome mixed = PackImport.InstallPack(accepted, "Synthetic Pack", partial, partialPrior);
            probe.Check("a replace gives a member new to the pack a fresh id, and another pack's member under the same key is not written: " + mixed.Message,
                mixed.Complete && mixed.Replaced && !partialPrior.ContainsKey(".Helper")
                && partial.Installs.Any(i => i.Key == "synthetic-pack-alpha") && partial.Installs.Any(i => i.Key == "synthetic-pack-helper")
                && !partial.Installs.Any(i => i.Key == "other-pack-helper")
                && mixed.Message.IndexOf("1 member(s) written again", StringComparison.Ordinal) >= 0
                && mixed.Message.IndexOf("2 new member(s) added", StringComparison.Ordinal) >= 0
                && mixed.Message.IndexOf("no longer in this pack", StringComparison.Ordinal) < 0);

            // No earlier install: nothing to replace, and the install is the one it always was.
            var fresh = new RecordingPackPreviewManager();
            fresh.Installed.Add("synthetic-pack-alpha");
            Dictionary<string, string> nothing = PackImport.PriorInstall(fresh, accepted.PackId);
            PackInstallOutcome first = PackImport.InstallPack(accepted, "Synthetic Pack", fresh, nothing.Count > 0 ? nothing : null);
            probe.Check("WITNESS with no earlier install of the pack, Install pack installs as before (a clash with another companion is suffixed): "
                        + string.Join(", ", fresh.Installs.Select(i => i.Key)),
                nothing.Count == 0 && first.Complete && !first.Replaced && fresh.Installs.Count == 3
                && fresh.Installs[2].Key == "synthetic-pack-alpha-2"
                && first.Message.StartsWith("Installed the pack: 3 member(s).", StringComparison.Ordinal));
        }
    }
}
