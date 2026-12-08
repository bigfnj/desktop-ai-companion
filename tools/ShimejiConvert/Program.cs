using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using DesktopAICompanion.Tools.ShimejiConvert.Emit;
using DesktopAICompanion.Tools.ShimejiConvert.Shimeji;

namespace DesktopAICompanion.Tools.ShimejiConvert
{
    /// <summary>
    /// Console entry point for the Shimeji -> animations.xml converter (BACKLOG #4).
    ///
    /// The first verb is deliberately not "convert" but "verify": before emitting a single pet, the tool
    /// has to prove it can read, grade and re-emit the 22 pets this repo already ships. Those pets are a
    /// free correctness corpus for the output half of the converter -- if the round-trip cannot survive a
    /// hand-authored pet, it will not survive a generated one, and the failure would otherwise be blamed
    /// on the Shimeji mapping.
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length == 0) return Usage();

            switch (args[0])
            {
                case "verify":
                    if (args.Length != 2) return Usage();
                    return Verify(args[1]);
                case "classify":
                    if (args.Length != 2) return Usage();
                    return Classify(args[1]);
                case "selftest":
                    if (args.Length == 1) return SelfTest();
                    if (args.Length == 2) return FocusedSelfTest(args[1]);
                    return Usage();
                case "composite":
                    if (args.Length != 4) return Usage();
                    return Composite(args[1], args[2], args[3]);
                case "convert":
                    if (args.Length != 5) return Usage();
                    return ConvertVerb(args[1], args[2], args[3], args[4]);
                case "convertbundle":
                    if (args.Length != 3) return Usage();
                    return ConvertBundleVerb(args[1], args[2]);
                case "convertroot":
                    if (args.Length != 2 && args.Length != 3) return Usage();
                    return ConvertRoot(args[1], args.Length == 3 ? args[2] : null);
                case "paritypack":
                {
                    // Decision 64: recovery of a next entry naming no root behaviour only on the explicit flag, which
                    // may stand anywhere after the verb; the positional arguments are as before.
                    string[] rest = args.Skip(1).Where(a => a != "--recover-missing-next").ToArray();
                    bool recover = rest.Length != args.Length - 1;
                    if (args.Count(a => a == "--recover-missing-next") > 1 || (rest.Length != 2 && rest.Length != 3)) return Usage();
                    return ParityPack(rest[0], rest[1], rest.Length == 3 ? rest[2] : null, recover);
                }
                case "rebalance":
                    if (args.Length != 2) return Usage();
                    return Rebalance(args[1]);
                case "reweight":
                    if (args.Length != 2) return Usage();
                    return Reweight(args[1]);
                case "rejump":
                    if (args.Length != 2) return Usage();
                    return Rejump(args[1]);
                case "reloop":
                    if (args.Length != 2 && args.Length != 3) return Usage();
                    return Reloop(args[1], args.Length == 3 ? args[2] : null);
                case "reclimb":
                    if (args.Length != 2) return Usage();
                    return Reclimb(args[1]);
                case "restsplit":
                    if (args.Length != 2) return Usage();
                    return RestSplit(args[1]);
                case "dedupe":
                    if (args.Length != 2) return Usage();
                    return Dedupe(args[1]);
                case "undirect":
                    if (args.Length != 2) return Usage();
                    return Undirect(args[1]);
                case "reground":
                    if (args.Length != 2) return Usage();
                    return Reground(args[1]);
                default:
                    return Usage();
            }
        }

        private static int Usage()
        {
            Console.Error.WriteLine("ShimejiConvert -- Shimeji skin -> desktopPet animations.xml (offline)");
            Console.Error.WriteLine();
            Console.Error.WriteLine("  verify <PetsDir>   Grade every pet under <PetsDir> with the app's own validator,");
            Console.Error.WriteLine("                     run the reachability pass, and round-trip the XML.");
            Console.Error.WriteLine("  classify <ConfDir> Parse a Shimeji conf dir (actions.xml + behaviors.xml) and print the");
            Console.Error.WriteLine("                     Group 1/2/3 fidelity census: what converts cleanly, what degrades,");
            Console.Error.WriteLine("                     and what is dropped as residue.");
            Console.Error.WriteLine("  selftest [source-ir|tick-emitter|pack-conversion|sound-resolve|classic-emitter|cli-roundtrip|compositor|classifier|bundle]");
            Console.Error.WriteLine("                     Run all engine self-tests or one focused synthetic group.");
            Console.Error.WriteLine("  paritypack <PackDir> <OutDir> [MainMember] [--recover-missing-next]");
            Console.Error.WriteLine("                     Test tooling: lower the supported literal tick subset and write each member");
            Console.Error.WriteLine("                     plus its source parity map. Refuse unsupported constructs and existing outputs.");
            Console.Error.WriteLine("                     A cross-member pack requires its main image set explicitly.");
            Console.Error.WriteLine("                     --recover-missing-next drops a next entry naming no root behaviour, with a");
            Console.Error.WriteLine("                     WARNING line (policy:next-missing-dropped); without it such an entry refuses.");
            Console.Error.WriteLine("                     One the source never selects (all conditions literal, and Frequency 0 or a");
            Console.Error.WriteLine("                     false condition) is dropped either way, with a WARNING line");
            Console.Error.WriteLine("                     (TICK_NEXT_MISSING_UNSELECTABLE).");
            Console.Error.WriteLine("                     Recovery also drops a played sound clip the host cannot carry (past 60 s, past the");
            Console.Error.WriteLine("                     per-clip limit, or the largest while the member's clips pass the document");
            Console.Error.WriteLine("                     total), with a WARNING line (policy:sound-clip-dropped); without it they refuse.");
            Console.Error.WriteLine("  composite <ConfDir> <ImgDir> <out.png>");
            Console.Error.WriteLine("                     DEV: composite a real skin's sprites into one magenta-KEYED sheet and");
            Console.Error.WriteLine("                     write it, for eyeballing. The keyed variant: edges come out jagged here");
            Console.Error.WriteLine("                     where convert ships smooth alpha. Point at an external clone.");
            Console.Error.WriteLine("  convert <ConfDir> <ImgDir> <SkinName> <out.xml>");
            Console.Error.WriteLine("                     Convert a Shimeji skin to a desktopPet animations.xml and write it");
            Console.Error.WriteLine("                     plus <out.xml>.residue.txt. Exit 0 only if the pet is accepted");
            Console.Error.WriteLine("                     (valid + round-trips + fully reachable). Pass - as <ConfDir> to");
            Console.Error.WriteLine("                     use the bundled base conf (a sprites-only skin).");
            Console.Error.WriteLine("  convertbundle <BundleDir> <out.xml>");
            Console.Error.WriteLine("                     Convert a modern Android Shimeji JSON+WebP bundle (manifest.json +");
            Console.Error.WriteLine("                     animation.json + sprites/*.webp) to a desktopPet animations.xml and");
            Console.Error.WriteLine("                     write it plus <out.xml>.residue.txt. Prints ACCEPTED and exits 0 only");
            Console.Error.WriteLine("                     if the pet is accepted (valid + round-trips + fully reachable).");
            Console.Error.WriteLine("  rebalance <PetsDir>");
            Console.Error.WriteLine("                     Migration: re-time already-emitted locomotion animations under <PetsDir>");
            Console.Error.WriteLine("                     to the current walk-time budget (so a slow walk no longer glides for");
            Console.Error.WriteLine("                     ~36s in one direction), rewriting only the pets that change through the");
            Console.Error.WriteLine("                     engine's own parser + serializer. Non-converted pets are left untouched.");
            Console.Error.WriteLine("  reweight <PetsDir>");
            Console.Error.WriteLine("                     Migration: re-weight the hub transitions of already-converted pets under");
            Console.Error.WriteLine("                     <PetsDir> through the current damped curve + minimum-share floor, so an");
            Console.Error.WriteLine("                     animation can no longer be technically reachable but practically never");
            Console.Error.WriteLine("                     played. Only touches pets whose header says they came from ShimejiConvert");
            Console.Error.WriteLine("                     AND are still at the pre-damping format version; hand-authored pets and");
            Console.Error.WriteLine("                     already-migrated pets are skipped, so it is safe to re-run.");
            Console.Error.WriteLine("  rejump <PetsDir>");
            Console.Error.WriteLine("                     Migration: give already-converted jumps the three-phase shape -- an arc");
            Console.Error.WriteLine("                     solved for a fixed height at a flat pace, a hand-off to `fall` when the");
            Console.Error.WriteLine("                     arc outlives the drop, and a landing that re-jumps or runs instead of");
            Console.Error.WriteLine("                     flipping and standing still. Rises too weak to be jumps are flattened.");
            Console.Error.WriteLine("                     Needs no source skins (no new sprite frames are involved). Same two gates");
            Console.Error.WriteLine("                     as reweight, so hand-authored and already-migrated pets are skipped.");
            Console.Error.WriteLine("  reloop <PetsDir> [<BundlesDir>]");
            Console.Error.WriteLine("                     Migration: stop a performance that merely travels -- a trip, a bounce --");
            Console.Error.WriteLine("                     from carrying locomotion's \"65% do it again\" self-edge, which made a pet");
            Console.Error.WriteLine("                     stumble 2.9 times in a row on average. Classifies by the Type the bundled");
            Console.Error.WriteLine("                     conf declares for the action NAME, so walks, climbs and grabs keep their");
            Console.Error.WriteLine("                     loops. Names the conf does not know are left alone AND printed. Needs no");
            Console.Error.WriteLine("                     source skins. Same two gates as reweight, so re-running is safe.");
            Console.Error.WriteLine("                     Give it a directory of source .zip skins and it also takes a name->Type");
            Console.Error.WriteLine("                     census across that corpus, which answers names the bundled conf lacks.");
            Console.Error.WriteLine("                     Only UNANIMOUS names count: one the corpus disputes stays unresolved.");
            Console.Error.WriteLine("  reground <PetsDir>");
            Console.Error.WriteLine("                     Migration: give a non-locomotion jump somewhere to go at a screen side,");
            Console.Error.WriteLine("                     the screen top and a window top. Before it, such a state's only border");
            Console.Error.WriteLine("                     edges were taskbar and window-bottom, so any other border left NOTHING");
            Console.Error.WriteLine("                     eligible: the host returned -1 and the pet walked off the screen and");
            Console.Error.WriteLine("                     respawned, re-rolling its monitor under multiscreen. Measured across the");
            Console.Error.WriteLine("                     54 shipped companions: 87 (state, situation) pairs in 14 converted pets.");
            Console.Error.WriteLine("                     Selects on the measured SHAPE -- a border whose every edge is taskbar or");
            Console.Error.WriteLine("                     window-bottom -- so a state with an answer already is never touched.");
            Console.Error.WriteLine("                     Adds only situations not already covered, so re-running is safe. Routes");
            Console.Error.WriteLine("                     to fall, matching the emitter. Numbers only, so no source skins.");
            Console.Error.WriteLine("  reclimb <PetsDir>");
            Console.Error.WriteLine("                     Migration: let a wall climb and a ceiling walk CROSS the surface in one");
            Console.Error.WriteLine("                     sequence instead of stopping every ~32px and rolling a 34% chance of");
            Console.Error.WriteLine("                     letting go, which put the screen ceiling 1 in 203,000 wall entries away.");
            Console.Error.WriteLine("                     Constant speed, flat interval, and enough repeats to cross any screen.");
            Console.Error.WriteLine("                     STATIC holds keep their time budget. Numbers only, so no source skins.");
            Console.Error.WriteLine("  restsplit <PetsDir>");
            Console.Error.WriteLine("                     Migration: split the rest dwell by role -- keep the HUB (return-to pose)");
            Console.Error.WriteLine("                     brief so the pet does not loiter, and lengthen every other idle to 9-12s");
            Console.Error.WriteLine("                     so a performance (sprawl, eat, dangle-legs) is long enough to watch.");
            Console.Error.WriteLine("                     Takes a pet at format 0.5 or 0.6. RETIRED AND REPLACED `restdwell`, which");
            Console.Error.WriteLine("                     inverted when the rest target was redefined from ~1.2s to 11s: it then");
            Console.Error.WriteLine("                     LENGTHENED every rest it touched, hub included, while printing");
            Console.Error.WriteLine("                     \"N rest(s) shortened\". Numbers only, so no source skins.");
            Console.Error.WriteLine("  dedupe <PetsDir>");
            Console.Error.WriteLine("                     Migration: drop sprite cells byte-identical to another cell, re-grid the");
            Console.Error.WriteLine("                     sheet and renumber every <frame>. Pixels only -- it proves every");
            Console.Error.WriteLine("                     animation renders the same images in the same order, and keeps the");
            Console.Error.WriteLine("                     original sheet for any pet the smaller grid does not actually shrink.");
            Console.Error.WriteLine("  undirect <PetsDir>");
            Console.Error.WriteLine("                     Migration: drop the _left / _right suffix from action names. A converted");
            Console.Error.WriteLine("                     pet mirrors its whole sheet on <action>flip</action>, so every animation");
            Console.Error.WriteLine("                     already plays both ways and the suffix reads as a limit it does not have.");
            Console.Error.WriteLine("                     Skips any rename that would collide or become a magic name. Names only.");
            return 2;
        }

        // The converted pets under a directory: every child holding an animations.xml, sorted. verify and the nine
        // migration verbs each carried this walk and its "found none" line, ten copies, one of which had already
        // drifted in its message text (F421). The line is printed here so a caller's only step is the exit code.
        private static List<string> ConvertedPetDirectories(string petsDirectory)
        {
            var pets = new List<string>();
            foreach (string candidate in Directory.GetDirectories(petsDirectory))
                if (File.Exists(Path.Combine(candidate, "animations.xml"))) pets.Add(candidate);
            pets.Sort(StringComparer.OrdinalIgnoreCase);
            if (pets.Count == 0) Console.Error.WriteLine("Found no <dir>\\animations.xml under " + petsDirectory);
            return pets;
        }

        private delegate bool TextRoundTrip(string xml, out string error);

        private static int Verify(string petsDirectory)
        {
            return Verify(petsDirectory, ShimejiEngine.RoundTrips);
        }

        // The round-trip check is a parameter so the cli-roundtrip self-test can record what Verify hands it.
        // The check must get the file's TEXT, not the parsed DTO, or information a parse loses is invisible to
        // it; the DTO keeps every schema-valid field since N-cxr-conv-01, so no real file can show the
        // difference any more and the self-test asks the question directly.
        private static int Verify(string petsDirectory, TextRoundTrip roundTrips)
        {
            if (!Directory.Exists(petsDirectory))
            {
                Console.Error.WriteLine("No such directory: " + petsDirectory);
                return 2;
            }

            List<string> pets = ConvertedPetDirectories(petsDirectory);
            if (pets.Count == 0) return 2;

            Console.WriteLine(
                "pet".PadRight(20) + "KiB".PadLeft(7) + "anim".PadLeft(6) + "edge".PadLeft(6) +
                "term".PadLeft(6) + "unreach".PadLeft(9) + "  round-trip  valid");
            Console.WriteLine(new string('-', 78));

            int invalid = 0;
            int roundTripFailures = 0;
            int disconnected = 0;
            // Converted pets must be FULLY connected; hand-authored ones are reported but not failed. The
            // difference is authorship: a converter that strands an animation is a bug in the emitter or a
            // migration, and today the true value across every converted pet is zero (the count itself is
            // pinned further down, where the invariant script reads it). An artist's own graph is theirs.
            // Provenance-unknown pets are counted separately and SAID, never silently exempted.
            var convertedStranded = new List<string>();
            int handAuthoredStranded = 0;
            int unknownProvenanceStranded = 0;

            foreach (string petDirectory in pets)
            {
                string name = Path.GetFileName(petDirectory);
                string path = Path.Combine(petDirectory, "animations.xml");
                string xml = File.ReadAllText(path, Encoding.UTF8);
                double kib = new FileInfo(path).Length / 1024.0;

                XmlData.RootNode root;
                string error;
                bool valid = ShimejiEngine.TryValidate(xml, out root, out error);

                string graphCells = "".PadLeft(6) + "".PadLeft(6) + "".PadLeft(6) + "".PadLeft(9);
                string roundTrip = "-";

                if (valid)
                {
                    GraphReport report = ShimejiEngine.Analyze(root);
                    if (!report.IsConnected)
                    {
                        disconnected++;
                        string author = root.Header != null ? (root.Header.Author ?? "") : null;
                        if (author == null || author.Length == 0)
                            unknownProvenanceStranded++;
                        else if (string.Equals(author, PetEmitter.ConvertedAuthor, StringComparison.Ordinal))
                            convertedStranded.Add(name + ": " + DescribeUnreachable(root, report.Unreachable));
                        else
                            handAuthoredStranded++;
                    }

                    graphCells =
                        report.AnimationCount.ToString().PadLeft(6) +
                        report.EdgeCount.ToString().PadLeft(6) +
                        report.Terminal.Count.ToString().PadLeft(6) +
                        report.Unreachable.Count.ToString().PadLeft(9);

                    string roundTripError;
                    roundTrip = roundTrips(xml, out roundTripError) ? "ok" : "FAIL";
                    if (roundTrip == "FAIL")
                    {
                        roundTripFailures++;
                        Console.WriteLine(
                            name.PadRight(20) + kib.ToString("F0").PadLeft(7) + graphCells +
                            "  " + roundTrip.PadRight(11) + "ok");
                        Console.WriteLine("      round-trip: " + roundTripError);
                        continue;
                    }
                }
                else
                {
                    invalid++;
                }

                Console.WriteLine(
                    name.PadRight(20) + kib.ToString("F0").PadLeft(7) + graphCells +
                    "  " + roundTrip.PadRight(11) + (valid ? "ok" : "INVALID"));

                if (!valid) Console.WriteLine("      validator: " + error);
            }

            Console.WriteLine();
            Console.WriteLine("pets " + pets.Count +
                              "   invalid " + invalid +
                              "   round-trip failures " + roundTripFailures +
                              "   with unreachable animations " + disconnected);

            Console.WriteLine("   of those: converted " + convertedStranded.Count +
                              "   hand-authored " + handAuthoredStranded +
                              "   provenance unknown " + unknownProvenanceStranded);

            // A shipped pet failing the app's own validator, or failing to survive its own DTOs, means the
            // harness is wrong -- not the pet.
            //
            // Unreachable animations used to be reported and never failed, because whether hand-authored pets
            // are fully connected was an open question. It is answered: all 32 CONVERTED pets are fully
            // connected, and the seven hand-authored sheep each strand two. So a converted pet stranding an
            // animation is now a failure -- it means an emitter change or a migration quietly cut a pose off
            // from the graph, which is invisible in-app (the pose simply never plays) and is exactly what a
            // user cannot report except as "I have never seen this animation".
            //
            // Hand-authored pets stay reported-only: an artist's graph is theirs, and the standing rule here
            // is not to retime or rewire hand-authored content.
            if (convertedStranded.Count > 0)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine("FAIL: " + convertedStranded.Count +
                    " converted pet(s) have animations nothing can reach:");
                foreach (string entry in convertedStranded) Console.Error.WriteLine("   " + entry);
                Console.Error.WriteLine("A converted pet's graph is generated, so an unreachable pose is an " +
                    "emitter or migration bug, not a choice.");
            }
            if (unknownProvenanceStranded > 0)
                Console.Error.WriteLine("NOTE: " + unknownProvenanceStranded +
                    " pet(s) with no author could not be classified, so they were not held to the converted rule.");

            return invalid == 0 && roundTripFailures == 0 && convertedStranded.Count == 0 ? 0 : 1;
        }

        /// <summary>Name the unreachable animations, not just their ids. "id 27" tells the reader nothing;
        /// "turn (id 27)" tells them which pose stopped playing, which is the whole point of the message.</summary>
        private static string DescribeUnreachable(XmlData.RootNode root, List<int> ids)
        {
            var names = new Dictionary<int, string>();
            if (root.Animations != null && root.Animations.Animation != null)
                foreach (XmlData.AnimationNode a in root.Animations.Animation)
                    if (a != null) names[a.Id] = a.Name ?? "";
            var parts = new List<string>();
            foreach (int id in ids)
            {
                string n;
                parts.Add(names.TryGetValue(id, out n) && n.Length > 0
                    ? n + " (id " + id + ")"
                    : "id " + id);
            }
            return string.Join(", ", parts);
        }

        private static int Classify(string confDirectory)
        {
            if (!Directory.Exists(confDirectory))
            {
                Console.Error.WriteLine("No such directory: " + confDirectory);
                return 2;
            }

            ShimejiConfig config;
            try
            {
                config = ShimejiParser.ParseConfDirectory(confDirectory);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Parse failed: " + ex.Message);
                return 2;
            }

            foreach (FidelityGroup g in new[] { FidelityGroup.Group1, FidelityGroup.Group2, FidelityGroup.Group3 })
            {
                var inGroup = config.Actions.Where(a => a.Group == g).ToList();
                Console.WriteLine();
                Console.WriteLine(string.Format("----- {0} ({1} actions) -----", g, inGroup.Count));
                foreach (ShimejiAction a in inGroup)
                {
                    string cls = a.Class != null ? " Class=" + a.Class : "";
                    string border = a.BorderType != null ? " Border=" + a.BorderType : "";
                    Console.WriteLine(string.Format("  {0,-30} Type={1}{2}{3}", a.Name, a.Type, cls, border));
                    Console.WriteLine("       -> " + a.Reason);
                }
            }

            int g1 = config.Actions.Count(a => a.Group == FidelityGroup.Group1);
            int g2 = config.Actions.Count(a => a.Group == FidelityGroup.Group2);
            int g3 = config.Actions.Count(a => a.Group == FidelityGroup.Group3);
            int cg1 = config.BehaviorConditions.Count(c => c.Group == FidelityGroup.Group1);
            int cg2 = config.BehaviorConditions.Count(c => c.Group == FidelityGroup.Group2);

            Console.WriteLine();
            Console.WriteLine(string.Format("actions {0}   Group1 {1}   Group2 {2}   Group3 {3}",
                config.Actions.Count, g1, g2, g3));
            Console.WriteLine(string.Format("behavior conditions {0}   maps-cleanly(G1) {1}   needs-state(G2) {2}",
                config.BehaviorConditions.Count, cg1, cg2));
            return 0;
        }

        private static int FocusedSelfTest(string group)
        {
            string detail;
            bool ok;
            if (group == "source-ir") ok = SourceIrSelfTest.Run(out detail);
            else if (group == "sound-resolve") ok = SoundResolveSelfTest.Run(out detail);
            else if (group == "classic-emitter") ok = EmitterSelfTest.Run(out detail);
            else if (group == "tick-emitter") ok = TickPackEmitterSelfTest.Run(out detail);
            else if (group == "pack-conversion") ok = PackConversionSelfTest.Run(out detail);
            else if (group == "cli-roundtrip") ok = CliRoundTripSelfTest(out detail);
            // The sprite compositor and its file loader on their own (N-audit-1106-161), without the emitter
            // suites that the aggregate and classic-emitter runs bundle with it.
            else if (group == "compositor") ok = CompositorSelfTest.Run(out detail);
            // One of the compositor suite's named classic-route cases on its own (N-converter-classic-predecode-budget-01,
            // N-converter-duplicate-action-early-01), as bundle/<case> runs one bundle case.
            else if (group.StartsWith("compositor/", StringComparison.Ordinal))
                ok = CompositorSelfTest.Run(out detail, group.Substring("compositor/".Length));
            // The parser and classifier fixture, and the Android bundle path, on their own (lane
            // burndown/w7-converter-1), so a mutation case on either grades one suite rather than all thirteen.
            else if (group == "classifier") ok = ClassifierSelfTest.Run(out detail);
            else if (group == "bundle") ok = BundleSelfTest.Run(out detail);
            // One of the bundle suite's named budget cases on its own (N-tick-decode-predecode-residual-01), so a mutation case
            // grades that case's labels without the rest of the suite's fixtures beside them.
            else if (group.StartsWith("bundle/", StringComparison.Ordinal))
                ok = BundleSelfTest.Run(out detail, group.Substring("bundle/".Length));
            else if (group.StartsWith("pack-conversion/", StringComparison.Ordinal))
                ok = PackConversionSelfTest.Run(out detail, group.Substring("pack-conversion/".Length));
            else if (group.StartsWith("tick-emitter/", StringComparison.Ordinal))
                ok = TickPackEmitterSelfTest.Run(out detail, group.Substring("tick-emitter/".Length));
            else return Usage();
            Console.WriteLine(detail);
            Console.WriteLine(EngineSelfTest.CountPrefix + "1");
            Console.WriteLine(ok ? "SELFTEST PASS" : "SELFTEST FAIL");
            return ok ? 0 : 1;
        }

        private static int SelfTest()
        {
            string detail;
            int ran;
            bool ok = EngineSelfTest.RunAll(out detail, out ran);
            Console.WriteLine(detail);
            string cliDetail;
            bool cliOk = CliRoundTripSelfTest(out cliDetail);
            ran++;
            Console.WriteLine(cliDetail);
            if (!cliOk) ok = false;
            // The same sentinel tests/Invoke-SelfTests.ps1 prints, so a gate can assert how many suites ran and
            // not only the exit code: a deleted registration line then shows as a number (F452).
            Console.WriteLine(EngineSelfTest.CountPrefix + ran.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Console.WriteLine(ok ? "SELFTEST PASS" : "SELFTEST FAIL");
            return ok ? 0 : 1;
        }

        // Run Verify itself: an engine-only test cannot catch a caller switching back to the DTO overload,
        // after parse-time information has already gone. Both fixtures use one valid, entirely synthetic pet.
        private static bool CliRoundTripSelfTest(out string detail)
        {
            var failures = new List<string>();
            string symbols = "symbols not read";
            string directory = Path.Combine(Path.GetTempPath(), "dp-cli-roundtrip-" + Guid.NewGuid().ToString("N"));
            TextWriter previousOut = Console.Out, previousError = Console.Error;
            try
            {
                string petDirectory = Path.Combine(directory, "Synthetic");
                Directory.CreateDirectory(petDirectory);
                byte[] png, ico;
                using (var bitmap = new System.Drawing.Bitmap(8, 8))
                using (var stream = new MemoryStream())
                {
                    bitmap.SetPixel(0, 0, System.Drawing.Color.Coral);
                    bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                    png = stream.ToArray();
                    ico = IconBuilder.BuildIco(bitmap);
                }
                var root = new XmlData.RootNode
                {
                    Header = new XmlData.HeaderNode { Author = "Synthetic", Title = "CLI fidelity", Petname = "Synthetic",
                        Version = "1", Info = "Synthetic self-test", Application = "1", Icon = Convert.ToBase64String(ico) },
                    Image = new XmlData.ImageNode { TilesX = 1, TilesY = 1, Png = Convert.ToBase64String(png), Transparency = "Alpha" },
                    Spawns = new XmlData.SpawnsNode { Spawn = new[] { new XmlData.SpawnNode { Id = 1, Probability = 100,
                        X = "0", Y = "0", Next = new XmlData.NextNode { Value = 1, Probability = 100 } } } },
                    Animations = new XmlData.AnimationsNode { Animation = new[] { new XmlData.AnimationNode { Id = 1, Name = "fall",
                        Start = new XmlData.MovingNode { X = "0", Y = "0", Interval = "100" },
                        End = new XmlData.MovingNode { X = "0", Y = "0", Interval = "100" },
                        Sequence = new XmlData.SequenceNode { Frame = new[] { 0 }, RepeatCount = "0",
                            Next = new[] { new XmlData.NextNode { Value = 1, Probability = 100 } } } } } },
                    Childs = new XmlData.ChildsNode { Child = new XmlData.ChildNode[0] },
                    Sounds = new XmlData.SoundsNode { Sound = new XmlData.SoundNode[0] },
                };
                string path = Path.Combine(petDirectory, "animations.xml");
                string original = ShimejiEngine.Serialize(root), error;
                XmlData.RootNode parsed;
                if (!ShimejiEngine.TryValidate(original, out parsed, out error))
                    failures.Add("CLI_ROUNDTRIP_WITNESS: faithful synthetic pet is invalid: " + error);
                else
                {
                    File.WriteAllText(path, original, new UTF8Encoding(false));
                    using (var output = new StringWriter(CultureInfo.InvariantCulture))
                    {
                        Console.SetOut(output); Console.SetError(output);
                        int exit = Verify(directory);
                        if (exit != 0 || !output.ToString().Contains("round-trip failures 0"))
                            failures.Add("CLI_ROUNDTRIP_WITNESS: Verify refused a faithful synthetic pet");
                    }
                    // A schema-valid child/next probability: lost while parsing until N-cxr-conv-01, kept now.
                    XElement withChild = XElement.Parse(original);
                    XNamespace ns = withChild.Name.Namespace;
                    withChild.Element(ns + "childs").Add(new XElement(ns + "child", new XAttribute("animationid", 1),
                        new XElement(ns + "x", "0"), new XElement(ns + "y", "0"),
                        new XElement(ns + "next", new XAttribute("probability", 37), 1)));
                    if (!ShimejiEngine.TryValidate(withChild.ToString(), out parsed, out error))
                        failures.Add("CLI_ROUNDTRIP_PARSE_WITNESS: child/next fixture is invalid: " + error);
                    else
                    {
                        File.WriteAllText(path, withChild.ToString(), new UTF8Encoding(false));
                        using (var output = new StringWriter(CultureInfo.InvariantCulture))
                        {
                            Console.SetOut(output); Console.SetError(output);
                            int exit = Verify(directory);
                            if (exit != 0 || !output.ToString().Contains("round-trip failures 0"))
                                failures.Add("CLI_ROUNDTRIP_CHILD_NEXT: Verify refused a child/next probability the DTO keeps");
                        }
                        // Verify hands its check the file's TEXT. The recording check refuses with a marker, so the
                        // run must report that refusal too: a Verify that checked the parsed DTO instead never calls it.
                        string handed = null;
                        TextRoundTrip recording = delegate(string xml, out string recordError)
                        {
                            handed = xml;
                            recordError = "synthetic refusal from the recording check";
                            return false;
                        };
                        using (var output = new StringWriter(CultureInfo.InvariantCulture))
                        {
                            Console.SetOut(output); Console.SetError(output);
                            int exit = Verify(directory, recording);
                            if (exit != 1 || handed != withChild.ToString()
                                || !output.ToString().Contains("round-trip: synthetic refusal from the recording check")
                                || !output.ToString().Contains("invalid 0   round-trip failures 1"))
                                failures.Add("CLI_ROUNDTRIP_PARSE_LOSS: Verify did not hand its round-trip check the file's text");
                        }
                    }
                }
                CheckCliPreflight(directory, failures);
                CheckPairPublication(directory, failures);
                CheckMissingDocumentVerbs(directory, failures);
                symbols = CheckSymbolsNameNoBuildFolder(failures);
            }
            catch (Exception ex) { failures.Add("CLI_ROUNDTRIP_EXCEPTION: " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                Console.SetOut(previousOut); Console.SetError(previousError);
                try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
                catch (Exception ex) { failures.Add("CLI_ROUNDTRIP_CLEANUP: " + ex.Message); }
            }
            detail = failures.Count == 0
                ? "cli-roundtrip self-test: PASS faithful Verify input accepted; child/next probability kept; Verify hands its check the file's text; " + symbols
                : string.Join(Environment.NewLine, failures.Select(f => "FAIL " + f));
            return failures.Count == 0;
        }

        /// <summary>
        /// N-bd-closure2-02: the two dlls this repository compiles into the converter's folder name no build folder, so
        /// ParityRun.ConverterSha256, which hashes them as the parity trace header's converter witness, gives one commit
        /// one value in every checkout. Both projects build Release with DebugType embedded and the repository root
        /// mapped to /_/; under the pdbonly they had, each CodeView record named its PDB by the absolute obj\Release
        /// path. Read back the way a debugger would, one verdict per dll: the CodeView path is not drive- or
        /// share-rooted, an embedded portable PDB with documents is present (the gate runs this build, and a throwing
        /// suite's FAIL line needs its frame to resolve to a line, RA-382), every document sits under /_/, there is no
        /// Source Link record at all (both projects turn it off, N-bd-w12-review-04), and the compilation-options
        /// record names no absolute path. WITNESS: the engine's table names a src\ file it compiles by link, the axis
        /// a map keyed on the project directory alone would leave absolute. The compilation-options test runs on
        /// synthetic records in every configuration first; a Debug build keeps its full separate PDB on purpose and
        /// says so. Each Release dll that passes then grades its own walk (N-bd-w13-review-03): the walk read exactly
        /// one compilation-options record naming language C#, and that record with a drive path planted in it fails
        /// with CLI_SYMBOLS_RECORD_PATH.
        /// </summary>
        private static string CheckSymbolsNameNoBuildFolder(List<string> failures)
        {
            CheckRecordPathTest(failures);
#if DEBUG
            return "symbols NOT checked: a Debug build keeps its full separate PDB on purpose, and the Release build is the witness";
#else
            CheckAssemblySymbols(typeof(Program).Assembly, null, failures);
            CheckAssemblySymbols(typeof(ShimejiEngine).Assembly, "/src/dotNet/SafeScript.cs", failures);
            return "both converter dlls embed symbols that name no build folder";
#endif
        }

        // The two module-level Portable PDB records that hold text, by their kind GUIDs from the Portable PDB format.
        private static readonly Guid SourceLinkRecord = new Guid("CC110556-A091-4D38-9FEC-25AB9A351A6A");
        private static readonly Guid CompilationOptionsRecord = new Guid("B5FEEC05-8CD0-4A83-96DA-466284BB4BD8");

        /// <summary>
        /// Whether a record's text names an absolute Windows path: a drive root with either slash, or a share root
        /// (UNC) with either slash. N-bd-w12-review-04: the first cut matched a backslash drive path only, so D:/work
        /// and \\host\share passed. The lookbehinds keep a URL out: "https:" has a letter before its colon, and its
        /// two slashes follow a colon. Read as raw text, which is how the compilation-options record holds its values.
        /// </summary>
        private static bool RecordNamesAbsolutePath(string text)
        {
            return System.Text.RegularExpressions.Regex.IsMatch(text, @"(?<![A-Za-z])[A-Za-z]:[\\/]|(?<![:\\/])(\\\\|//)[^\\/\s]");
        }

        /// <summary>
        /// The compilation-options test on synthetic records, in every configuration. No build input this repository
        /// sets puts a path in that record (measured on both dlls: version, compiler-version, language,
        /// source-file-count, output-kind, optimization, platform, runtime-version, language-version, define), so the
        /// walk over the real dlls alone never shows the test catching anything. One record per root shape, and a
        /// WITNESS record in the shape the build writes, with a mapped root and a URL beside it, that must read as
        /// naming none. This grades the pattern; CheckAssemblySymbols grades its use on the record each real dll
        /// carries.
        /// </summary>
        private static void CheckRecordPathTest(List<string> failures)
        {
            string[][] rooted =
            {
                new[] { "a backslash drive path", "language\0C#\0key\0D:\\work\\repo\\x.cs" },
                new[] { "a forward-slash drive path", "language\0C#\0key\0D:/work/repo/x.cs" },
                new[] { "a UNC share path", "language\0C#\0key\0\\\\host\\share\\repo\\x.cs" },
                new[] { "a forward-slash share path", "language\0C#\0key\0//host/share/repo/x.cs" },
            };
            foreach (string[] record in rooted)
                if (!RecordNamesAbsolutePath(record[1]))
                    failures.Add("CLI_SYMBOLS_RECORD_TEST: the compilation-options test misses " + record[0]);
            string clean = "language\0C#\0runtime-version\010.0.0+0123456789abcdef\0define\0TRACE,RELEASE\0key\0/_/src/x.cs\0key\0https://example.invalid/x";
            if (RecordNamesAbsolutePath(clean))
                failures.Add("CLI_SYMBOLS_RECORD_TEST_WITNESS: the compilation-options test reads a mapped root or a URL as an absolute path");
            if (RecordNamesAbsolutePath("key\0///folder"))
                failures.Add("CLI_SYMBOLS_RECORD_SLASH_WITNESS: a third slash started a share inside a separator run");
            if (RecordNamesAbsolutePath("key\0" + @"\\\folder"))
                failures.Add("CLI_SYMBOLS_RECORD_BACKSLASH_WITNESS: a third backslash started a share inside a separator run");
        }

        private static void CheckAssemblySymbols(System.Reflection.Assembly assembly, string linkedWitness, List<string> failures)
        {
            string location = assembly.Location;
            if (string.IsNullOrEmpty(location) || !File.Exists(location))
            {
                failures.Add("CLI_SYMBOLS_WITNESS: " + assembly.GetName().Name + " has no file to read its symbols from");
                return;
            }
            string name = Path.GetFileName(location);
            SymbolsRead read = ReadSymbols(location);
            int before = failures.Count;
            GradeSymbols(name, read, linkedWitness, failures);
            if (failures.Count != before) return;
            // The walk's own grader (N-bd-w13-review-03). Neither real record holds a path, so a walk that skipped the
            // record (a wrong kind GUID) or graded something other than its text passed exactly like one that read it.
            // WITNESS first: the walk read one compilation-options record and it holds the pair language = C#. Measured
            // on both Release dlls: each carries exactly one such record, NUL-terminated, and one other module record,
            // the binary metadata-references list, which does not hold that pair (a Source Link map, the other text
            // kind the walk reads, is JSON with no NUL in it). Then the same grader, given that record with one more
            // key whose value is a drive path, in the record's own key NUL value NUL shape, must answer
            // CLI_SYMBOLS_RECORD_PATH and nothing else. Run only on a dll that passed, so a mutation that already fails
            // one rung reports that rung once. Rejected: a planted record built from scratch, which would grade the
            // grader but not its use on the text the walk read.
            if (read.OptionsRecords.Count != 1 || !("\0" + read.OptionsRecords[0]).Contains("\0language\0C#\0"))
            {
                failures.Add("CLI_SYMBOLS_RECORD_WITNESS: " + name + " gave the walk no single compilation-options record naming language C#; records read: "
                    + read.OptionsRecords.Count.ToString(CultureInfo.InvariantCulture));
                return;
            }
            if (read.OptionsSourceBytes.Count != 1 || !Encoding.UTF8.GetBytes(read.OptionsRecords[0]).SequenceEqual(read.OptionsSourceBytes[0]))
            {
                failures.Add("CLI_SYMBOLS_RECORD_BYTES: " + name + " decoded compilation options differ from the full metadata blob");
                return;
            }
            var planted = new List<string>();
            read.OptionsRecords[0] += "planted\0D:\\obj\\Release\\planted.cs\0";
            GradeSymbols(name, read, linkedWitness, planted);
            if (planted.Count != 1 || !planted[0].StartsWith("CLI_SYMBOLS_RECORD_PATH: " + name + " ", StringComparison.Ordinal))
                failures.Add("CLI_SYMBOLS_RECORD_PLANTED: " + name + "'s own compilation-options record passed the record check with a drive path planted in it");
        }

        /// <summary>What the walk read from one dll's debug directory, kept apart from the verdict so the self-test can
        /// grade the real record again with a path planted in it (N-bd-w13-review-03).</summary>
        private sealed class SymbolsRead
        {
            public string CodeView;
            public bool Embedded;
            public readonly List<string> Documents = new List<string>();
            public string SourceLink;
            public readonly List<string> OptionsRecords = new List<string>();
            public readonly List<byte[]> OptionsSourceBytes = new List<byte[]>();
        }

        private static SymbolsRead ReadSymbols(string location)
        {
            var read = new SymbolsRead();
            using (FileStream file = File.OpenRead(location))
            using (var pe = new System.Reflection.PortableExecutable.PEReader(file))
            {
                foreach (System.Reflection.PortableExecutable.DebugDirectoryEntry entry in pe.ReadDebugDirectory())
                {
                    if (entry.Type == System.Reflection.PortableExecutable.DebugDirectoryEntryType.CodeView)
                        read.CodeView = pe.ReadCodeViewDebugDirectoryData(entry).Path;
                    else if (entry.Type == System.Reflection.PortableExecutable.DebugDirectoryEntryType.EmbeddedPortablePdb)
                    {
                        read.Embedded = true;
                        using (System.Reflection.Metadata.MetadataReaderProvider provider = pe.ReadEmbeddedPortablePdbDebugDirectoryData(entry))
                        {
                            System.Reflection.Metadata.MetadataReader pdb = provider.GetMetadataReader();
                            foreach (System.Reflection.Metadata.DocumentHandle handle in pdb.Documents)
                                read.Documents.Add(pdb.GetString(pdb.GetDocument(handle).Name));
                            // The module's TEXT records. A Source Link record fails by its PRESENCE (N-bd-w12-review-04):
                            // both projects set EnableSourceLink false, and a record whose keys never name the build
                            // folder still carries the commit in its URLs, which the witness must not hash. Keys mapped
                            // to /_/ (ContinuousIntegrationBuild with Source Link on), forward-slash and share keys all
                            // passed the drive-path test this record had. The compilation options are kept as text for
                            // GradeSymbols to read for an absolute path. The binary records are not read as text, where a
                            // stray byte run could look like a drive.
                            foreach (System.Reflection.Metadata.CustomDebugInformationHandle handle in pdb.CustomDebugInformation)
                            {
                                System.Reflection.Metadata.CustomDebugInformation record = pdb.GetCustomDebugInformation(handle);
                                if (record.Parent.Kind != System.Reflection.Metadata.HandleKind.ModuleDefinition) continue;
                                Guid kind = pdb.GetGuid(record.Kind);
                                if (kind != SourceLinkRecord && kind != CompilationOptionsRecord) continue;
                                if (kind == CompilationOptionsRecord)
                                {
                                    // Read the source span independently of the text handed to GradeSymbols.
                                    var blob = pdb.GetBlobReader(record.Value);
                                    read.OptionsSourceBytes.Add(blob.ReadBytes(blob.RemainingBytes));
                                }
                                string text = Encoding.UTF8.GetString(pdb.GetBlobBytes(record.Value));
                                if (kind == SourceLinkRecord) { if (read.SourceLink == null) read.SourceLink = text; }
                                else read.OptionsRecords.Add(text);
                            }
                        }
                    }
                }
            }
            return read;
        }

        /// <summary>One verdict per dll from what the walk read, the first failing rung only.</summary>
        private static void GradeSymbols(string name, SymbolsRead read, string linkedWitness, List<string> failures)
        {
            string rootedRecord = null;
            foreach (string text in read.OptionsRecords)
                if (rootedRecord == null && RecordNamesAbsolutePath(text)) rootedRecord = ShownRecord(text);
            string codeView = read.CodeView;
            bool rootedCodeView = codeView != null
                && ((codeView.Length >= 2 && char.IsLetter(codeView[0]) && codeView[1] == ':') || codeView.StartsWith(@"\\", StringComparison.Ordinal));
            string unmapped = read.Documents.FirstOrDefault(d => !d.StartsWith("/_/", StringComparison.Ordinal));
            if (rootedCodeView)
                failures.Add("CLI_SYMBOLS_BUILD_PATH: " + name + " names its PDB by an absolute build path: " + codeView);
            else if (!read.Embedded || read.Documents.Count == 0)
                failures.Add("CLI_SYMBOLS_NOT_EMBEDDED: " + name + " carries no embedded portable PDB with documents, the Release shape both converter projects set");
            else if (unmapped != null)
                failures.Add("CLI_SYMBOLS_DOCUMENT_PATH: " + name + " names a source document outside the mapped /_/ root: " + unmapped);
            else if (read.SourceLink != null)
                failures.Add("CLI_SYMBOLS_SOURCE_LINK: " + name + " carries a Source Link record, which both converter projects turn off: " + ShownRecord(read.SourceLink));
            else if (rootedRecord != null)
                failures.Add("CLI_SYMBOLS_RECORD_PATH: " + name + " names an absolute path in its compilation options record: " + rootedRecord);
            else if (linkedWitness != null && !read.Documents.Any(d => d.EndsWith(linkedWitness, StringComparison.Ordinal)))
                failures.Add("CLI_SYMBOLS_WITNESS: " + name + " names no document ending " + linkedWitness + ", so the linked-source axis went unread");
        }

        private static string ShownRecord(string text)
        {
            return (text.Length > 160 ? text.Substring(0, 160) : text).Replace('\0', ' ');
        }

        private static void CheckCliPreflight(string parent, List<string> failures)
        {
            string conf = Path.Combine(parent, "full-sheet", "conf"), img = Path.Combine(parent, "full-sheet", "img");
            Directory.CreateDirectory(conf); Directory.CreateDirectory(img);
            var poses = new StringBuilder();
            using (var bitmap = new System.Drawing.Bitmap(8, 8))
            {
                for (int i = 0; i < SpriteSheetBuilder.MaxTiles; i++)
                {
                    // Distinct pixels keep the compositor's real dedup pass from creating a spare slot.
                    bitmap.SetPixel(0, 0, System.Drawing.Color.FromArgb(255, i / 256, i % 256, 17));
                    string name = "frame-" + i.ToString(CultureInfo.InvariantCulture) + ".png";
                    bitmap.Save(Path.Combine(img, name), System.Drawing.Imaging.ImageFormat.Png);
                    poses.Append("<Pose Image='/" + name + "' ImageAnchor='4,8' Velocity='0,0' Duration='1'/>");
                }
            }
            string prefix = "<Mascot xmlns='http://www.group-finity.com/Mascot'><ActionList><Action Name='Stand' Type='Stay' BorderType='Floor'><Animation>";
            string suffix = "</Animation></Action></ActionList></Mascot>";
            string path = Path.Combine(conf, "actions.xml"), outputPath = Path.Combine(parent, "preflight.xml");
            File.WriteAllText(path, prefix + poses + suffix, new UTF8Encoding(false));
            using (var output = new StringWriter(CultureInfo.InvariantCulture))
            {
                Console.SetOut(output); Console.SetError(output);
                if (ConvertVerb(conf, img, "Synthetic", outputPath) != 0 || !File.Exists(outputPath))
                    failures.Add("CLI_PREFLIGHT_WITNESS: a full sheet without an image-less pose was refused");
            }
            if (File.Exists(outputPath)) File.Delete(outputPath);
            if (File.Exists(outputPath + ".residue.txt")) File.Delete(outputPath + ".residue.txt");
            // The 1025th tile, the blank one an image-less pose plays. SpriteSheetBuilder reserves it before it fits
            // the sheet (N-bd-codex-converter-1-01), so this is now the compositor's tile-limit refusal rather than
            // the emitter's preflight; either way it must reach the caller's failure channel with its reason.
            File.WriteAllText(path, prefix + poses + "<Pose ImageAnchor='4,8' Velocity='0,0' Duration='1'/>" + suffix, new UTF8Encoding(false));
            using (var output = new StringWriter(CultureInfo.InvariantCulture))
            {
                Console.SetOut(output); Console.SetError(output);
                int exit = ConvertVerb(conf, img, "Synthetic", outputPath);
                if (exit != 1 || File.Exists(outputPath) || File.Exists(outputPath + ".residue.txt")
                    || !output.ToString().Contains("Convert failed: " + SpriteSheetBuilder.MaxTiles.ToString(CultureInfo.InvariantCulture)
                        + " distinct frames plus the blank tile an image-less pose needs exceeds the "
                        + SpriteSheetBuilder.MaxTiles.ToString(CultureInfo.InvariantCulture) + "-tile limit"))
                    failures.Add("CLI_PREFLIGHT_REFUSAL: a conversion refused before it had a document wrote an empty document or lost its reason");
            }
        }

        // Start the built CLI for each input format. Both output files already exist, so a refusal
        // has to preserve the last published pair as well as return the engine's diagnostic.
        private static void CheckMissingDocumentVerbs(string parent, List<string> failures)
        {
            string folder = Path.Combine(parent, "missing-document");
            string bundle = Path.Combine(folder, "bundle"), conf = Path.Combine(folder, "conf");
            BundleSelfTest.WriteDuplicateKeyFixture(bundle);
            Directory.CreateDirectory(conf);
            const string action = "<Action Name='stand' Type='Stay' BorderType='Floor'><Animation>" +
                "<Pose Image='/0000.png' ImageAnchor='16,40' Duration='1'/></Animation></Action>";
            File.WriteAllText(Path.Combine(conf, "actions.xml"), "<Mascot xmlns='http://www.group-finity.com/Mascot'><ActionList>" +
                action + action + "</ActionList></Mascot>", new UTF8Encoding(false));

            var problems = new List<string>();
            foreach (string verb in new[] { "convertbundle", "convert" })
            {
                string xml = Path.Combine(folder, verb + ".xml"), residue = xml + ".residue.txt";
                byte[] oldXml = Encoding.UTF8.GetBytes("earlier XML"), oldResidue = Encoding.UTF8.GetBytes("earlier residue");
                File.WriteAllBytes(xml, oldXml);
                File.WriteAllBytes(residue, oldResidue);
                var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(Program).Assembly.Location);
                start.ArgumentList.Add(verb);
                if (verb == "convertbundle") start.ArgumentList.Add(bundle);
                else
                {
                    start.ArgumentList.Add(conf);
                    start.ArgumentList.Add(Path.Combine(bundle, "sprites"));
                    start.ArgumentList.Add("Duplicate");
                }
                start.ArgumentList.Add(xml);
                using (var child = System.Diagnostics.Process.Start(start))
                {
                    if (child == null) { problems.Add(verb + " did not start"); continue; }
                    var stdout = child.StandardOutput.ReadToEndAsync();
                    var stderr = child.StandardError.ReadToEndAsync();
                    if (!child.WaitForExit(60000))
                    {
                        child.Kill(); child.WaitForExit();
                        problems.Add(verb + " timed out");
                        continue;
                    }
                    string message = stderr.GetAwaiter().GetResult().TrimEnd('\r', '\n');
                    bool unchanged = File.Exists(xml) && File.ReadAllBytes(xml).SequenceEqual(oldXml) &&
                        File.Exists(residue) && File.ReadAllBytes(residue).SequenceEqual(oldResidue);
                    if (child.ExitCode != 1 || message != "Convert failed: Duplicate action name 'stand'. Give each top-level action its own name." ||
                        stdout.GetAwaiter().GetResult().Trim().Length != 0 || !unchanged)
                        problems.Add(verb + " exit " + child.ExitCode + ", preserved pair " + unchanged + ", stderr " + message);
                }
            }
            if (problems.Count != 0) failures.Add("CLI_MISSING_DOCUMENT: " + string.Join(" | ", problems));
        }

        /// <summary>
        /// F-A22: convert publishes out.xml and its residue together or not at all (<see cref="PublishPair"/>). Each leg runs
        /// the real verb on a one-pose synthetic skin over an earlier pair. A residue destination that is a directory, or a
        /// read-only file, refuses the run with exit 1 and a line naming it, and out.xml keeps the earlier text; an out.xml
        /// destination that is a directory refuses it after the residue was replaced, and the earlier residue is put back.
        /// WITNESS: over a writable earlier pair the run replaces both. No leg may leave a staged file behind, and none may
        /// throw out of the verb, which is how the residue failure used to end the process.
        /// </summary>
        private static void CheckPairPublication(string parent, List<string> failures)
        {
            string root = Path.Combine(parent, "pair"), conf = Path.Combine(root, "conf"), img = Path.Combine(root, "img");
            string folder = Path.Combine(root, "out"), outXml = Path.Combine(folder, "pet.xml"), residue = outXml + ".residue.txt";
            Directory.CreateDirectory(conf); Directory.CreateDirectory(img); Directory.CreateDirectory(folder);
            using (var bitmap = new System.Drawing.Bitmap(8, 8))
            {
                bitmap.SetPixel(0, 0, System.Drawing.Color.Coral);
                bitmap.Save(Path.Combine(img, "stand.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
            File.WriteAllText(Path.Combine(conf, "actions.xml"), "<Mascot xmlns='http://www.group-finity.com/Mascot'><ActionList>"
                + "<Action Name='Stand' Type='Stay' BorderType='Floor'><Animation>"
                + "<Pose Image='/stand.png' ImageAnchor='4,8' Velocity='0,0' Duration='1'/></Animation></Action></ActionList></Mascot>",
                new UTF8Encoding(false));
            const string EarlierXml = "EARLIER-XML", EarlierResidue = "EARLIER-RESIDUE";
            var encoding = new UTF8Encoding(false);

            // One leg: the earlier pair is laid down, the real verb runs, and anything it throws is the leg's own failure (the
            // residue failure used to end the process), so each leg names at most one label.
            int Run(bool xmlIsDirectory, bool residueIsDirectory, bool residueReadOnly, out string said)
            {
                if (xmlIsDirectory) Directory.CreateDirectory(outXml); else File.WriteAllText(outXml, EarlierXml, encoding);
                if (residueIsDirectory) Directory.CreateDirectory(residue); else File.WriteAllText(residue, EarlierResidue, encoding);
                if (residueReadOnly) File.SetAttributes(residue, FileAttributes.ReadOnly);
                using (var output = new StringWriter(CultureInfo.InvariantCulture))
                {
                    Console.SetOut(output); Console.SetError(output);
                    try { return ConvertVerb(conf, img, "Synthetic", outXml); }
                    catch (Exception e)
                    {
                        output.Write(" [threw " + e.GetType().Name + ": " + e.Message + "]");
                        return -1;
                    }
                    finally { said = output.ToString(); }
                }
            }
            string Short(string said)
            {
                string flat = said.Replace("\r", " ").Replace("\n", " ").Trim();
                return flat.Length > 300 ? flat.Substring(0, 300) : flat;
            }
            string Left(string path)
            {
                if (Directory.Exists(path)) return "a directory";
                return File.Exists(path) ? "'" + File.ReadAllText(path) + "'" : "nothing";
            }
            void Clear()
            {
                foreach (string staged in Directory.GetFiles(folder, PairStagePrefix + "*"))
                {
                    failures.Add("CLI_PAIR_STAGE_LEFT: a leg left " + Path.GetFileName(staged));
                    File.Delete(staged);
                }
                foreach (string path in new[] { outXml, residue })
                {
                    if (Directory.Exists(path)) Directory.Delete(path, true);
                    else if (File.Exists(path)) { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); }
                }
            }
            string text, xmlAfter, residueAfter;
            int exit;

            // A directory where the residue goes: refused, named, and out.xml keeps the earlier text.
            try
            {
                exit = Run(false, true, false, out text);
                xmlAfter = Left(outXml);
                if (exit != 1 || xmlAfter != "'" + EarlierXml + "'" || !text.Contains("Write failed: " + residue))
                    failures.Add("CLI_PAIR_RESIDUE_DIRECTORY: a residue that cannot be written replaced out.xml or went unnamed (exit "
                        + exit + ", out.xml " + (xmlAfter.Length > 40 ? xmlAfter.Substring(0, 40) : xmlAfter) + "): " + Short(text));
            }
            finally { Clear(); }

            // A read-only residue from an earlier run: refused, named, and both files keep the earlier text.
            try
            {
                exit = Run(false, false, true, out text);
                xmlAfter = Left(outXml); residueAfter = Left(residue);
                if (exit != 1 || xmlAfter != "'" + EarlierXml + "'" || residueAfter != "'" + EarlierResidue + "'"
                    || !text.Contains("Write failed: " + residue))
                    failures.Add("CLI_PAIR_RESIDUE_READONLY: a read-only residue left a pair from two conversions or went unnamed (exit "
                        + exit + "): " + Short(text));
            }
            finally { Clear(); }

            // A directory where out.xml goes: the residue was replaced first, and is put back.
            try
            {
                exit = Run(true, false, false, out text);
                residueAfter = Left(residue);
                if (exit != 1 || residueAfter != "'" + EarlierResidue + "'" || !text.Contains("Write failed: " + outXml))
                    failures.Add("CLI_PAIR_XML_DIRECTORY: an out.xml that cannot be written left this run's residue or went unnamed (exit "
                        + exit + ", residue " + (residueAfter.Length > 40 ? residueAfter.Substring(0, 40) : residueAfter) + "): " + Short(text));
            }
            finally { Clear(); }

            // Ownership (Codex A's review): a second publisher of the same pair while this one holds it is refused by name and
            // changes nothing, between the two renames (it used to leave A's XML beside B's residue) and between a failed XML
            // rename and the rollback (A's rollback used to overwrite B's residue). Both legs publish text through PublishPair
            // itself, with the self-test seams playing B; each seam clears both seams before it runs B, so B runs plain.
            string B(out string second)
            {
                BeforeXmlMoveForSelfTest = null; BeforeRollbackForSelfTest = null;
                second = PublishPair(outXml, "B-XML", residue, "B-RESIDUE");
                return second;
            }
            string refusedBetween = null, refusedRollback = null;
            try
            {
                File.WriteAllText(outXml, EarlierXml, encoding); File.WriteAllText(residue, EarlierResidue, encoding);
                BeforeXmlMoveForSelfTest = delegate { B(out refusedBetween); };
                string first = PublishPair(outXml, "A-XML", residue, "A-RESIDUE");
                xmlAfter = Left(outXml); residueAfter = Left(residue);
                if (first != null || refusedBetween == null || !refusedBetween.Contains("another conversion is publishing this pair")
                    || xmlAfter != "'A-XML'" || residueAfter != "'A-RESIDUE'")
                    failures.Add("CLI_PAIR_OWNED_BETWEEN_RENAMES: a second publisher between the renames was not refused, or the pair is "
                        + xmlAfter + " beside " + residueAfter + " (first " + (first ?? "published") + "; second "
                        + (refusedBetween ?? "published") + ")");
            }
            finally { BeforeXmlMoveForSelfTest = null; BeforeRollbackForSelfTest = null; Clear(); }
            FileStream holder = null;
            try
            {
                File.WriteAllText(outXml, EarlierXml, encoding); File.WriteAllText(residue, EarlierResidue, encoding);
                // A's XML rename fails on a reader holding out.xml; the reader lets go before B runs, so B could publish whole.
                BeforeXmlMoveForSelfTest = delegate { holder = new FileStream(outXml, FileMode.Open, FileAccess.Read, FileShare.Read); };
                BeforeRollbackForSelfTest = delegate { holder.Dispose(); holder = null; B(out refusedRollback); };
                string first = PublishPair(outXml, "A-XML", residue, "A-RESIDUE");
                xmlAfter = Left(outXml); residueAfter = Left(residue);
                if (first == null || refusedRollback == null || !refusedRollback.Contains("another conversion is publishing this pair")
                    || xmlAfter != "'" + EarlierXml + "'" || residueAfter != "'" + EarlierResidue + "'")
                    failures.Add("CLI_PAIR_OWNED_THROUGH_ROLLBACK: a second publisher before the rollback was not refused, or the pair is "
                        + xmlAfter + " beside " + residueAfter + " (first " + (first ?? "published") + "; second "
                        + (refusedRollback ?? "published") + ")");
            }
            finally
            {
                BeforeXmlMoveForSelfTest = null; BeforeRollbackForSelfTest = null;
                if (holder != null) holder.Dispose();
                Clear();
            }
            // WITNESS: once a publish ends its ownership file is gone, and the next publisher of the pair publishes.
            try
            {
                string next = PublishPair(outXml, "C-XML", residue, "C-RESIDUE");
                if (next != null || File.Exists(outXml + PairOwnershipSuffix) || Left(outXml) != "'C-XML'" || Left(residue) != "'C-RESIDUE'")
                    failures.Add("CLI_PAIR_OWNERSHIP_RELEASED: a publisher after the others was refused or left its ownership file ("
                        + (next ?? "published") + ")");
            }
            finally { Clear(); }

            // A file already named <out.xml>.publishing (a leftover, or the caller's own) is never this call's to delete: on the
            // path that would have published and on the one that would have failed, the verb refuses by name, says nobody
            // holds it, and leaves it byte for byte with the earlier pair (Codex A's review of dc4019cd: OpenOrCreate with
            // DeleteOnClose deleted it on both paths).
            byte[] sentinel = encoding.GetBytes("caller-owned sentinel");
            string stray = outXml + PairOwnershipSuffix;
            var strayProblems = new List<string>();
            foreach (bool failing in new[] { false, true })
            {
                try
                {
                    File.WriteAllBytes(stray, sentinel);
                    exit = Run(false, failing, false, out text);
                    bool kept = File.Exists(stray) && Convert.ToBase64String(File.ReadAllBytes(stray)) == Convert.ToBase64String(sentinel);
                    if (exit != 1 || !kept || Left(outXml) != "'" + EarlierXml + "'"
                        || !text.Contains(stray + " already exists and no conversion holds it"))
                        strayProblems.Add((kept ? "kept" : "deleted or changed") + " on the " + (failing ? "failing" : "publishing")
                            + " path (exit " + exit + "): " + Short(text));
                }
                finally
                {
                    if (File.Exists(stray)) File.Delete(stray);
                    Clear();
                }
            }
            if (strayProblems.Count != 0)
                failures.Add("CLI_PAIR_STRAY_OWNERSHIP_FILE: a file already at " + Path.GetFileName(stray) + " was "
                    + string.Join("; and ", strayProblems));

            // A 203-character out.xml name, which 7e4d430d published (Codex A's review of 51b53d8e): its residue's name is 215
            // characters, and stage names built from it plus a 41-character suffix passed the 255-character limit.
            string longXml = Path.Combine(folder, new string('x', 199) + ".xml"), longResidue = longXml + ".residue.txt";
            try
            {
                File.WriteAllText(longXml, EarlierXml, encoding);
                File.WriteAllText(longResidue, EarlierResidue, encoding);
                using (var output = new StringWriter(CultureInfo.InvariantCulture))
                {
                    Console.SetOut(output); Console.SetError(output);
                    try { exit = ConvertVerb(conf, img, "Synthetic", longXml); }
                    catch (Exception e) { exit = -1; output.Write(" [threw " + e.GetType().Name + ": " + e.Message + "]"); }
                    text = output.ToString();
                }
                if (exit != 0 || Left(longXml) == "'" + EarlierXml + "'" || Left(longResidue) == "'" + EarlierResidue + "'")
                    failures.Add("CLI_PAIR_LONG_LEAF: a 203-character out.xml name was not published whole (exit " + exit + "): " + Short(text));
            }
            finally
            {
                foreach (string path in new[] { longXml, longResidue }) if (File.Exists(path)) File.Delete(path);
                Clear();
            }

            // A write that fails after its stage file was created (Codex A's review of 8e01c269): the stage is this call's from
            // the moment it exists, so the failure removes it, for the residue's stage and for the XML's, and the earlier pair
            // stays. The seam throws from inside WriteNew, after CreateNew and before the bytes are written, at the first
            // stage created (the residue's) or the second (the XML's), counted rather than named so the leg does not depend
            // on what the stages are called.
            var faultProblems = new List<string>();
            foreach (int faulted in new[] { 1, 2 })
            {
                try
                {
                    File.WriteAllText(outXml, EarlierXml, encoding); File.WriteAllText(residue, EarlierResidue, encoding);
                    int created = 0;
                    StageCreatedForSelfTest = delegate (string stage)
                    {
                        if (++created == faulted) throw new IOException("simulated write fault");
                    };
                    string refused;
                    try { refused = PublishPair(outXml, "A-XML", residue, "A-RESIDUE"); }
                    finally { StageCreatedForSelfTest = null; }
                    string[] left = Directory.GetFiles(folder, PairStagePrefix + "*");
                    foreach (string stage in left) File.Delete(stage);
                    if (refused == null || !refused.Contains("simulated write fault") || left.Length != 0
                        || Left(outXml) != "'" + EarlierXml + "'" || Left(residue) != "'" + EarlierResidue + "'")
                        faultProblems.Add("the " + (faulted == 1 ? "residue" : "XML") + " stage's fault left " + left.Length
                            + " stage(s) and the pair " + Left(outXml) + " beside " + Left(residue) + " (" + (refused ?? "published") + ")");
                }
                finally { Clear(); }
            }
            if (faultProblems.Count != 0)
                failures.Add("CLI_PAIR_STAGE_FAULT: " + string.Join("; and ", faultProblems));

            // WITNESS: a writable earlier pair is replaced whole.
            try
            {
                exit = Run(false, false, false, out text);
                if (exit != 0 || Left(outXml) == "'" + EarlierXml + "'" || Left(residue) == "'" + EarlierResidue + "'")
                    failures.Add("CLI_PAIR_WITNESS: a writable earlier pair was not replaced whole (exit " + exit + "): " + Short(text));
            }
            finally { Clear(); }
        }

        private static int Composite(string confDirectory, string imgDirectory, string outPng)
        {
            if (!Directory.Exists(confDirectory)) { Console.Error.WriteLine("No such conf directory: " + confDirectory); return 2; }
            if (!Directory.Exists(imgDirectory)) { Console.Error.WriteLine("No such img directory: " + imgDirectory); return 2; }

            ShimejiConfig config;
            try { config = ShimejiParser.ParseConfDirectory(confDirectory); }
            catch (Exception ex) { Console.Error.WriteLine("Parse failed: " + ex.Message); return 2; }

            SpriteSheet sheet;
            string error;
            if (!SpriteSheetBuilder.Build(PetEmitter.PosesToComposite(config), SpriteSheetBuilder.FileLoader(imgDirectory), false, out sheet, out error))
            {
                Console.Error.WriteLine("Composite failed: " + error);
                return 1;
            }

            File.WriteAllBytes(outPng, sheet.PngBytes);
            Console.WriteLine(string.Format(
                "sheet: {0}x{1} tiles, cell {2}x{3}, scale {4:0.###}, frames {5}, png {6:N0} bytes, projected XML {7:N0} bytes",
                sheet.TilesX, sheet.TilesY, sheet.CellWidth, sheet.CellHeight, sheet.Scale,
                sheet.FrameIndexByKey.Count, sheet.PngBytes.Length, sheet.ProjectedXmlBytes));
            Console.WriteLine("wrote " + outPng);
            return 0;
        }

        private static int ParityPack(string packDirectory, string outDirectory, string mainMember, bool recoverMissingNext)
        {
            try
            {
                IReadOnlyList<string> warnings;
                IReadOnlyList<string> outputs = TickPackEmitter.ConvertPack(packDirectory, outDirectory, mainMember, out warnings, recoverMissingNext);
                // A correction the lowering made on purpose (a dropped next entry, decision 55) is reported, never
                // silent: it is a policy divergence from the source (review D55-A). A never-selected entry dropped as a
                // source-compatible mapping (decision 117) is reported here too.
                foreach (string warning in warnings) Console.Error.WriteLine("WARNING " + warning);
                foreach (string output in outputs) Console.WriteLine("EMITTED " + output);
                return 0;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine("Tick pack refused: " + exception.Message);
                return 2;
            }
        }

        // DEV/batch: detect the skin(s) under a root dir (as Pet Studio's import does) and convert the first,
        // reporting a one-line tab-separated verdict. For measuring convert yield over a harvested collection;
        // no output file is written. Exit 0 = accepted.
        private static int ConvertRoot(string root, string outXml)
        {
            if (!Directory.Exists(root)) { Console.WriteLine("NO-DIR\t" + root); return 2; }
            string note;
            System.Collections.Generic.List<DetectedSkin> skins = SkinLayout.Detect(root, out note);
            if (skins == null || skins.Count == 0) { Console.WriteLine("DETECT-FAIL\t" + (note ?? "")); return 3; }
            DetectedSkin skin = skins[0];
            string error;
            ConversionResult r = ShimejiEngine.ConvertSkin(skin.ConfDir, skin.ImgDir, skin.Name, out error);
            if (r == null) { Console.WriteLine("CONVERT-FAIL\t" + error); return 1; }
            if (outXml != null && r.Accepted)
                File.WriteAllText(outXml, r.EmittedXml, new UTF8Encoding(false));
            int anims = r.Root != null && r.Root.Animations != null && r.Root.Animations.Animation != null
                ? r.Root.Animations.Animation.Length : 0;
            Console.WriteLine((r.Accepted ? "ACCEPTED" : "NOT-ACCEPTED") +
                "\tskins=" + skins.Count + "\tanims=" + anims + "\tvalid=" + r.Valid + "\troundtrip=" + r.RoundTrips + "\tbundled=" + skin.UsesBundledConf);
            PrintConversionError(r);
            return r.Accepted ? 0 : 1;
        }

        private static int ConvertBundleVerb(string bundleDir, string outXml)
        {
            if (!Directory.Exists(bundleDir)) { Console.Error.WriteLine("No such bundle directory: " + bundleDir); return 2; }
            if (!BundleConverter.IsBundle(bundleDir))
            {
                Console.Error.WriteLine("Not an Android Shimeji bundle (need manifest.json + animation.json): " + bundleDir);
                return 2;
            }

            // Take the display name from the manifest, so the header and residue label read nicely. The
            // directory LEAF is the fallback, which is more use to a CLI user than ConvertBundle's own
            // "Shimeji" -- and both separators are trimmed, because `convertbundle C:\pets\kopo/ out.xml` is a
            // path .NET accepts everywhere else while GetFileName of it, with only the backslash trimmed, was
            // the empty string and labelled the residue "skin: " (RA-367). The pre-parse costs two small JSON
            // reads once per process; ConvertBundle parses again because its contract stands alone.
            BundleInfo info;
            try { BundleParser.Parse(bundleDir, out info); }
            catch (Exception ex) { Console.Error.WriteLine("Parse failed: " + ex.Message); return 1; }
            string skinName = !string.IsNullOrWhiteSpace(info.Name)
                ? info.Name.Trim()
                : Path.GetFileName(bundleDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            string error;
            ConversionResult r = BundleConverter.ConvertBundle(bundleDir, skinName, out error);
            error = ConversionResult.MissingDocumentReason(r, error);
            if (error != null) return ReportMissingDocument(error);

            string residuePath = outXml + ".residue.txt";
            string unpublished = PublishPair(outXml, r.EmittedXml, residuePath, r.Residue.ToText(skinName));
            if (unpublished != null) { Console.Error.WriteLine("Write failed: " + unpublished); return 1; }

            int animCount = r.Root != null && r.Root.Animations != null && r.Root.Animations.Animation != null
                ? r.Root.Animations.Animation.Length : 0;
            int unreachable = r.Graph != null ? r.Graph.Unreachable.Count : -1;
            Console.WriteLine(string.Format(
                "pet: {0} animations, valid={1}, roundtrip={2}, unreachable={3}, accepted={4}",
                animCount, r.Valid, r.RoundTrips, unreachable, r.Accepted));
            Console.WriteLine(string.Format("residue: {0} dropped, {1} degraded", r.Residue.Dropped.Count, r.Residue.Degraded.Count));
            Console.WriteLine("wrote " + outXml);
            Console.WriteLine("wrote " + residuePath);
            Console.WriteLine(r.Accepted ? "ACCEPTED" : "NOT-ACCEPTED");
            PrintConversionError(r);
            return r.Accepted ? 0 : 1;
        }

        /// <summary>
        /// The engine's reason, whenever it has one. Both convert verbs printed <c>r.Error</c> under
        /// <c>if (!r.Valid)</c> alone, and F427's fixed-point diagnostic is set exactly when the pet IS valid and
        /// does not round-trip, so a conversion that failed the fixed-point check printed
        /// <c>roundtrip=False, accepted=False</c>, exited 1 and wrote no reason anywhere a maintainer could read
        /// it without running the self-test (RA-372). Labelled by which check produced it.
        /// </summary>
        private static void PrintConversionError(ConversionResult r)
        {
            if (r == null || string.IsNullOrEmpty(r.Error)) return;
            Console.Error.WriteLine((r.Valid && !r.RoundTrips ? "roundtrip: " : "validator: ") + r.Error);
        }

        private static int ReportMissingDocument(string reason)
        {
            Console.Error.WriteLine("Convert failed: " + reason);
            return 1;
        }

        private static int ConvertVerb(string confDirectory, string imgDirectory, string skinName, string outXml)
        {
            bool bundled = confDirectory == "-";
            if (!bundled && !Directory.Exists(confDirectory)) { Console.Error.WriteLine("No such conf directory: " + confDirectory + " (pass - to use the bundled base conf)"); return 2; }
            if (!Directory.Exists(imgDirectory)) { Console.Error.WriteLine("No such img directory: " + imgDirectory); return 2; }

            string error;
            ConversionResult r = ShimejiEngine.ConvertSkin(bundled ? "" : confDirectory, imgDirectory, skinName, out error);
            error = ConversionResult.MissingDocumentReason(r, error);
            if (error != null) return ReportMissingDocument(error);

            string residuePath = outXml + ".residue.txt";
            string unpublished = PublishPair(outXml, r.EmittedXml, residuePath, r.Residue.ToText(skinName));
            if (unpublished != null) { Console.Error.WriteLine("Write failed: " + unpublished); return 1; }

            int animCount = r.Root != null && r.Root.Animations != null && r.Root.Animations.Animation != null
                ? r.Root.Animations.Animation.Length : 0;
            int unreachable = r.Graph != null ? r.Graph.Unreachable.Count : -1;
            Console.WriteLine(string.Format(
                "pet: {0} animations, valid={1}, roundtrip={2}, unreachable={3}, accepted={4}",
                animCount, r.Valid, r.RoundTrips, unreachable, r.Accepted));
            Console.WriteLine(string.Format("residue: {0} dropped, {1} degraded", r.Residue.Dropped.Count, r.Residue.Degraded.Count));
            Console.WriteLine("wrote " + outXml);
            Console.WriteLine("wrote " + residuePath);
            PrintConversionError(r);
            return r.Accepted ? 0 : 1;
        }

        /// <summary>
        /// F-A22 (phase F audit, 2026-12-01): a conversion's XML and its residue report are one result, so convert and
        /// convertbundle publish them together or not at all. Both are staged beside their destinations first, then each is
        /// moved over its destination in one rename, which refuses a directory or a read-only file there as File.WriteAllText
        /// did. The residue goes first: a residue that cannot be written now leaves the earlier out.xml as it was, where the
        /// verbs used to replace out.xml and then throw out of Main on the residue with no diagnostic, leaving the new XML
        /// beside the old residue. If the XML then fails, the residue is put back from the bytes read before it was replaced
        /// (or removed when there was none), so the pair on disk is the earlier one or this one, never one of each.
        ///
        /// The pair is OWNED for the whole publish, rollback included (Codex A's review of the first cut: a second publisher
        /// between this one's two renames left A's XML beside B's residue, and this one's rollback overwrote B's residue):
        /// <see cref="PairOwnershipSuffix"/> beside out.xml is CREATED exclusively before the first stage is written and closed,
        /// and so deleted, only after the rollback. A second call naming the same out.xml meanwhile is refused by name and
        /// touches nothing. Only a file this call created is ever deleted (Codex A's review of dc4019cd: opening with
        /// OpenOrCreate took deletion ownership of a caller's own file of that name, on success and on failure alike), so a
        /// file already there refuses the publish and is left byte for byte (<see cref="OwnershipRefusal"/>). Returns null,
        /// or the reason, naming the destination that failed.
        /// </summary>
        internal static string PublishPair(string xmlPath, string xml, string residuePath, string residue)
        {
            string ownership = xmlPath + PairOwnershipSuffix;
            FileStream owned;
            try
            {
                owned = new FileStream(ownership, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return xmlPath + ": " + OwnershipRefusal(ownership, e) + "; " + xmlPath + " and " + residuePath + " were left as they were";
            }
            var encoding = new UTF8Encoding(false);
            // Short stage names that do not grow with the destination's (Codex A's review of 51b53d8e: the residue's leaf plus a
            // 41-character suffix passed the 255-character name limit at a 203-character out.xml, which 7e4d430d accepted).
            // Each is created exclusively, so a stage never replaces a file, and removed only when this call created it.
            string unique = Guid.NewGuid().ToString("N").Substring(0, 16);
            string xmlStage = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(xmlPath)), PairStagePrefix + unique + ".x"), residueStage = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(residuePath)), PairStagePrefix + unique + ".r");
            bool xmlStaged = false, residueStaged = false;
            string failed = residuePath;
            byte[] earlierResidue = null;
            bool residuePublished = false;
            try
            {
                WriteNew(residueStage, residue, encoding, ref residueStaged);
                failed = xmlPath;
                WriteNew(xmlStage, xml, encoding, ref xmlStaged);
                failed = residuePath;
                if (File.Exists(residuePath)) earlierResidue = File.ReadAllBytes(residuePath);
                File.Move(residueStage, residuePath, true);
                residuePublished = true;
                failed = xmlPath;
                if (BeforeXmlMoveForSelfTest != null) BeforeXmlMoveForSelfTest();
                File.Move(xmlStage, xmlPath, true);
                return null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                string why = failed + ": " + e.Message;
                if (!residuePublished) return why + " (" + xmlPath + " and " + residuePath + " were left as they were)";
                if (BeforeRollbackForSelfTest != null) BeforeRollbackForSelfTest();
                try
                {
                    if (earlierResidue != null) File.WriteAllBytes(residuePath, earlierResidue);
                    else File.Delete(residuePath);
                    return why + " (" + xmlPath + " was left as it was and " + residuePath + " was put back)";
                }
                catch (Exception undo) when (undo is IOException || undo is UnauthorizedAccessException)
                {
                    return why + "; " + residuePath + " now describes this conversion and could not be put back: " + undo.Message;
                }
            }
            finally
            {
                // A stage left behind is litter, not a wrong result: the pair was decided above. Only this call's own.
                foreach (string stage in new[] { residueStaged ? residueStage : null, xmlStaged ? xmlStage : null })
                    try { if (stage != null && File.Exists(stage)) File.Delete(stage); }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
                // Released, and so deleted, only now: after the rollback, never between the two renames.
                owned.Dispose();
            }
        }

        /// <summary>The ownership file's suffix on out.xml (<see cref="PublishPair"/>).</summary>
        internal const string PairOwnershipSuffix = ".publishing";

        /// <summary>The prefix of PublishPair's two stage files, beside their destinations.</summary>
        internal const string PairStagePrefix = ".convert-";

        /// <summary>Write a new file, refusing one that is already there (FileMode.CreateNew). <paramref name="created"/> is set
        /// the moment the file exists and is this call's, BEFORE anything is written (Codex A's review of 8e01c269: set by the
        /// caller after the write, a write or close that threw left the new stage unowned, and nothing removed it).</summary>
        private static void WriteNew(string path, string text, Encoding encoding, ref bool created)
        {
            byte[] bytes = encoding.GetBytes(text);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                if (StageCreatedForSelfTest != null) StageCreatedForSelfTest(path);
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        /// <summary>F-A22: null except in the cli-roundtrip self-test's write-fault leg, which throws from it to play a write
        /// that fails after its stage file was created.</summary>
        internal static Action<string> StageCreatedForSelfTest;

        /// <summary>Why the ownership file could not be created, as far as the file itself says: one another conversion
        /// holds (it was created with no sharing, so a read of it fails); one nothing holds, which is a leftover or the
        /// caller's own file and is the user's to remove (it is only read, never deleted or truncated); or neither, when it
        /// could not be created at all or was gone again by the time it was looked at.</summary>
        internal static string OwnershipRefusal(string ownership, Exception failure)
        {
            if (Directory.Exists(ownership))
                return ownership + " is a directory; remove it, since a conversion publishing this pair creates a file there";
            if (!File.Exists(ownership))
                return "the ownership file " + ownership + " could not be created (" + failure.Message + "); if another conversion"
                    + " was publishing this pair it has finished, so try again";
            try
            {
                using (new FileStream(ownership, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
            }
            catch (Exception held) when (held is IOException || held is UnauthorizedAccessException)
            {
                return "another conversion is publishing this pair (" + ownership + " is held: " + held.Message + ")";
            }
            return ownership + " already exists and no conversion holds it: a leftover or another program's file, left as it is;"
                + " remove it if no conversion is running";
        }

        /// <summary>F-A22: null except in the cli-roundtrip self-test's ownership legs, which use them to play a second
        /// publisher of the same pair between this one's renames, and between a failed XML rename and the rollback.</summary>
        internal static Action BeforeXmlMoveForSelfTest, BeforeRollbackForSelfTest;

        /// <summary>
        /// Write a migrated animations.xml back, PRESERVING the byte-level encoding of the file it
        /// replaces: the UTF-8 BOM if it had one, and LF line endings if it used them.
        ///
        /// ONE WRITER FOR EVERY MIGRATION VERB, because seven of the eight that existed when it was written
        /// used to strip the BOM (reground, the ninth, adopted it from its first day; the count is not
        /// repeated here again, RA-366). Measured 2026-09-28: 19 of the 54 shipped
        /// Companions/*/animations.xml begin EF BB BF and 18 of those are converter output. reweight,
        /// rebalance, rejump, reclimb, restsplit, dedupe and undirect all wrote `new UTF8Encoding(false)`
        /// unconditionally; only reloop, the most recently written, detected and restored it.
        ///
        /// WHY IT MATTERS, and it is not tidiness. catalog.json records a sha256 of each companion's
        /// animations.xml as SERVED from raw.githubusercontent, which is the committed blob.
        /// .gitattributes (`* text=auto eol=lf`) normalises the CRLF the serializer emits, but git
        /// does NOT normalise a BOM. So a verb that strips it rewrites 18 blobs for no functional
        /// change and invalidates their recorded hashes: a content change on line 1 of 18 files,
        /// buried under whatever the verb was actually there to fix, and caught only afterwards by
        /// Test-ContentCatalogIntegrity.ps1 once the churn is already committed.
        ///
        /// Detected from the file on disk, which at this point is still the unmodified original, so
        /// no verb's read path has to change to use this.
        /// </summary>
        private static void WritePetXmlPreservingEncoding(string path, string outXml)
        {
            byte[] existing = File.ReadAllBytes(path);
            bool hadBom = existing.Length >= 3 &&
                          existing[0] == 0xEF && existing[1] == 0xBB && existing[2] == 0xBF;
            bool hadCrLf = false;
            for (int i = 1; i < existing.Length; i++)
                if (existing[i] == 0x0A) { hadCrLf = existing[i - 1] == 0x0D; break; }

            if (!hadCrLf) outXml = outXml.Replace("\r\n", "\n");
            File.WriteAllText(path, outXml, new UTF8Encoding(hadBom));
        }

        /// <summary>
        /// The TAIL every migration verb shares, once: serialise the edited pet through the engine, prove the
        /// app's validator still takes it, prove no animation was stranded, and only then overwrite the file
        /// with its encoding preserved. False with <paramref name="failure"/> set (a "FAIL (...)" clause the verb
        /// prints under its own name and padding) when either proof fails, and nothing is written.
        ///
        /// Nine verbs carried this as nine copies (N-deadcode-03), and two of them -- reweight and rebalance --
        /// had drifted to skipping the reachability proof. That proof is the converter's own acceptance bar
        /// and costs a graph pass; a verb that rewrites weights or repeat counts cannot strand anything, so the
        /// two never failed it, and running it for them is the price of one copy. The HEAD of each verb (which
        /// format versions it accepts, whether it writes when nothing changed) stays per verb: reloop and
        /// restsplit each admit two versions, rebalance none, and undirect must write even when it renamed
        /// nothing, so a shared head would be four switches pretending to be one policy.
        /// </summary>
        private static bool CommitMigratedPet(string path, XmlData.RootNode root, out string failure)
        {
            failure = null;
            string outXml = ShimejiEngine.Serialize(root);
            XmlData.RootNode reparsed;
            string reError;
            if (!ShimejiEngine.TryValidate(outXml, out reparsed, out reError))
            {
                failure = "FAIL (re-validate: " + reError + ")";
                return false;
            }
            GraphReport graph = ShimejiEngine.Analyze(reparsed);
            if (graph != null && graph.Unreachable.Count > 0)
            {
                failure = "FAIL (unreachable after migration: " + string.Join(",", graph.Unreachable) + ")";
                return false;
            }
            WritePetXmlPreservingEncoding(path, outXml);
            return true;
        }

        /// <summary>
        /// Re-weight the hub transitions of already-converted pets through the current curve.
        ///
        /// Why a migration rather than a re-conversion: the source Shimeji skins are deliberately NOT in this
        /// repo (IP), so the shipped animations.xml is the only artefact available. That turns out to be
        /// enough, because the old emitter wrote weight = HubBaseWeight + frequency, so the source frequency
        /// is exactly (probability - HubBaseWeight) and can be pushed back through the new curve.
        ///
        /// That recovery is ALSO why this must not run twice on the same pet: a second pass would treat an
        /// already-damped weight as a raw frequency. Hence the format-version gate rather than a "looks
        /// about right" heuristic.
        /// </summary>
        private static int Reweight(string petsDirectory)
        {
            if (!Directory.Exists(petsDirectory)) { Console.Error.WriteLine("No such directory: " + petsDirectory); return 2; }

            List<string> pets = ConvertedPetDirectories(petsDirectory);
            if (pets.Count == 0) return 2;

            int petsChanged = 0, skipped = 0, failures = 0;
            foreach (string petDir in pets)
            {
                string name = Path.GetFileName(petDir);
                string path = Path.Combine(petDir, "animations.xml");
                string xml = File.ReadAllText(path, Encoding.UTF8);

                XmlData.RootNode root;
                string error;
                if (!ShimejiEngine.TryValidate(xml, out root, out error))
                {
                    Console.WriteLine(name.PadRight(36) + " SKIP (invalid: " + error + ")");
                    skipped++;
                    continue;
                }

                // Two gates, both required. The author gate keeps this off hand-authored pets entirely -- the
                // shipped sheep have real author names and must never be re-weighted. The version gate makes
                // the run idempotent.
                if (root.Header == null ||
                    !string.Equals(root.Header.Author, PetEmitter.ConvertedAuthor, StringComparison.Ordinal))
                {
                    Console.WriteLine(name.PadRight(36) + " skip (not converter output)");
                    skipped++;
                    continue;
                }
                if (!string.Equals(root.Header.Version, PetEmitter.ConvertedFormatVersionFlatWeights, StringComparison.Ordinal))
                {
                    Console.WriteLine(name.PadRight(36) + SkipOrStranded(root.Header.Version));
                    skipped++;
                    continue;
                }
                if (root.Animations == null || root.Animations.Animation == null)
                {
                    Console.WriteLine(name.PadRight(36) + " skip (no animations)");
                    skipped++;
                    continue;
                }

                // The hub is the animation fanning out to the most others; in every converted skin that is the
                // idle state the behaviour tree returns to.
                XmlData.AnimationNode hub = null;
                foreach (XmlData.AnimationNode a in root.Animations.Animation)
                {
                    if (a == null || a.Sequence == null || a.Sequence.Next == null) continue;
                    if (hub == null || a.Sequence.Next.Length > hub.Sequence.Next.Length) hub = a;
                }
                if (hub == null || hub.Sequence.Next.Length < 2)
                {
                    Console.WriteLine(name.PadRight(36) + " skip (no hub to re-weight)");
                    skipped++;
                    continue;
                }

                XmlData.NextNode[] edges = hub.Sequence.Next;
                var weights = new List<int>(edges.Length);
                int hubSelfIndex = -1;
                for (int i = 0; i < edges.Length; i++)
                {
                    int frequency = Math.Max(0, edges[i].Probability - PetEmitter.HubBaseWeight);
                    weights.Add(PetEmitter.HubWeightFromFrequency(frequency));
                    // The hub's own re-selection edge keeps the bare baseline; see ApplyMinimumShare.
                    if (edges[i].Value == hub.Id) { hubSelfIndex = i; weights[i] = PetEmitter.HubBaseWeight; }
                }
                PetEmitter.ApplyMinimumShare(weights, hubSelfIndex, PetEmitter.HubMinimumSharePercent);

                int changedEdges = 0;
                for (int i = 0; i < edges.Length; i++)
                    if (edges[i].Probability != weights[i]) { edges[i].Probability = weights[i]; changedEdges++; }

                root.Header.Version = PetEmitter.NextFormatVersionAfter(root.Header.Version);

                string commitFailure;
                if (!CommitMigratedPet(path, root, out commitFailure))
                {
                    Console.Error.WriteLine(name.PadRight(36) + " " + commitFailure);
                    failures++;
                    continue;
                }
                petsChanged++;

                // Report the rarest REAL animation, excluding the hub's own re-selection edge. That edge is
                // deliberately pinned to the baseline, so including it would report ~0.6% on a pet whose
                // animations are all comfortably above the floor -- a misleading number that looks like a bug.
                int total = weights.Sum();
                int rarest = int.MaxValue;
                for (int i = 0; i < weights.Count; i++)
                    if (i != hubSelfIndex && weights[i] < rarest) rarest = weights[i];
                double worst = (total > 0 && rarest != int.MaxValue) ? rarest * 100.0 / total : 0;
                Console.WriteLine(name.PadRight(36) + " reweighted " + changedEdges + "/" + edges.Length +
                    " edges, rarest animation now " +
                    worst.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "%");
            }

            Console.WriteLine();
            Console.WriteLine("pets " + pets.Count + "   reweighted " + petsChanged +
                "   skipped " + skipped + "   failures " + failures);
            return failures == 0 ? 0 : 1;
        }

        // Migration: re-time already-emitted locomotion animations to the current walk-time budget without
        // re-converting from source. The emitter marks a locomotion spoke uniquely as repeat="6" with a
        // border that turns; recompute its repeat from the shipped interval x frame count via the SAME policy
        // the emitter now uses (PetEmitter.LocoRepeatCount), and rewrite only the pets that change -- through
        // the engine's own parser + serializer, so a file's encoding/shape is untouched apart from the repeat
        // attribute. Pets that aren't converter output (no matching loco spoke) are left exactly as they are.
        private static int Rebalance(string petsDirectory)
        {
            if (!Directory.Exists(petsDirectory)) { Console.Error.WriteLine("No such directory: " + petsDirectory); return 2; }

            List<string> pets = ConvertedPetDirectories(petsDirectory);
            if (pets.Count == 0) return 2;

            int petsChanged = 0, animsChanged = 0, failures = 0;
            foreach (string petDir in pets)
            {
                string name = Path.GetFileName(petDir);
                string path = Path.Combine(petDir, "animations.xml");
                string xml = File.ReadAllText(path, Encoding.UTF8);

                XmlData.RootNode root;
                string error;
                if (!ShimejiEngine.TryValidate(xml, out root, out error))
                {
                    Console.WriteLine(name.PadRight(28) + " SKIP (invalid: " + error + ")");
                    continue;
                }
                // The AUTHOR gate every sibling migration has, and this one's usage text has always claimed
                // ("Non-converted pets are left untouched"). It was true in practice and not by construction:
                // run against all 22 hand-authored companions, every one came back byte-identical, because
                // none of their locomotion animations happened to match the retiming criteria. That is luck,
                // not a guarantee, and it is the only migration that was relying on it.
                if (root.Header == null ||
                    !string.Equals(root.Header.Author, PetEmitter.ConvertedAuthor, StringComparison.Ordinal))
                {
                    Console.WriteLine(name.PadRight(28) + " skip (not converter output)"); continue;
                }
                if (root.Animations == null || root.Animations.Animation == null) { Console.WriteLine(name.PadRight(28) + " unchanged"); continue; }

                // id -> name, so a border's target can be recognised by name ("turn" marks a loco spoke).
                var nameById = new Dictionary<int, string>();
                foreach (XmlData.AnimationNode a in root.Animations.Animation)
                    if (a != null) nameById[a.Id] = a.Name;

                int changedHere = 0;
                foreach (XmlData.AnimationNode a in root.Animations.Animation)
                {
                    if (a == null || a.Sequence == null) continue;
                    if (!string.Equals(a.Sequence.RepeatCount, "6", StringComparison.Ordinal)) continue;   // only the emitter's loco spokes
                    if (!TurnsAtBorder(a, nameById)) continue;                                              // and only a walk-and-turn

                    int frames = a.Sequence.Frame != null ? a.Sequence.Frame.Length : 0;
                    int passMs = frames * IntervalMs(a);
                    string updated = PetEmitter.LocoRepeatCount(passMs)
                        .ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (!string.Equals(updated, a.Sequence.RepeatCount, StringComparison.Ordinal))
                    {
                        a.Sequence.RepeatCount = updated;
                        changedHere++;
                    }
                }

                if (changedHere == 0) { Console.WriteLine(name.PadRight(28) + " unchanged"); continue; }

                string commitFailure;
                if (!CommitMigratedPet(path, root, out commitFailure))
                {
                    Console.Error.WriteLine(name.PadRight(28) + " " + commitFailure);
                    failures++;
                    continue;
                }
                petsChanged++; animsChanged += changedHere;
                Console.WriteLine(name.PadRight(28) + " rebalanced " + changedHere + " loco animation(s)");
            }

            Console.WriteLine();
            Console.WriteLine("pets " + pets.Count + "   changed " + petsChanged +
                "   loco animations retimed " + animsChanged + "   failures " + failures);
            return failures == 0 ? 0 : 1;
        }

        /// <summary>
        /// Migration: give every already-emitted jump the three-phase shape (solved arc -&gt; descent -&gt;
        /// landing).
        ///
        /// A migration rather than a re-conversion, for the same reason `reweight` was one: nothing here needs
        /// a source skin, because no new sprite FRAME is involved. The jump uses the tiles it already had; what
        /// changes is the arc's numbers, the sequence's exit and the border's landing set. Re-converting the 25
        /// affected pets would regenerate 25 sprite sheets to produce identical pixels, and would silently wipe
        /// Hornet's hand-edited fall/Grapple3 frame swap.
        ///
        /// Every policy value comes from PetEmitter, so this and a fresh conversion cannot disagree.
        /// </summary>
        private static int Rejump(string petsDirectory)
        {
            if (!Directory.Exists(petsDirectory)) { Console.Error.WriteLine("No such directory: " + petsDirectory); return 2; }

            List<string> pets = ConvertedPetDirectories(petsDirectory);
            if (pets.Count == 0) return 2;

            int petsChanged = 0, skipped = 0, failures = 0, arced = 0, flattened = 0;
            foreach (string petDir in pets)
            {
                string name = Path.GetFileName(petDir);
                string path = Path.Combine(petDir, "animations.xml");

                XmlData.RootNode root;
                string error;
                if (!ShimejiEngine.TryValidate(File.ReadAllText(path, Encoding.UTF8), out root, out error))
                {
                    Console.WriteLine(name.PadRight(36) + " SKIP (invalid: " + error + ")");
                    skipped++;
                    continue;
                }

                // The same two gates reweight uses. The author gate keeps this off the hand-authored sheep
                // absolutely -- they have real jumps, authored frame by frame, and re-arcing one would replace
                // an artist's 14-frame launch with a converter's guess. The version gate makes a run idempotent.
                if (root.Header == null ||
                    !string.Equals(root.Header.Author, PetEmitter.ConvertedAuthor, StringComparison.Ordinal))
                {
                    Console.WriteLine(name.PadRight(36) + " skip (not converter output)");
                    skipped++;
                    continue;
                }
                if (!string.Equals(root.Header.Version, PetEmitter.ConvertedFormatVersionLooseJumps, StringComparison.Ordinal))
                {
                    Console.WriteLine(name.PadRight(36) + SkipOrStranded(root.Header.Version));
                    skipped++;
                    continue;
                }
                if (root.Animations == null || root.Animations.Animation == null)
                {
                    Console.WriteLine(name.PadRight(36) + " skip (no animations)");
                    skipped++;
                    continue;
                }

                XmlData.AnimationNode[] all = root.Animations.Animation;
                XmlData.AnimationNode hub = null, fall = null;
                foreach (XmlData.AnimationNode a in all)
                {
                    if (a == null) continue;
                    if (string.Equals(a.Name, "fall", StringComparison.OrdinalIgnoreCase)) fall = a;
                    if (a.Sequence == null || a.Sequence.Next == null) continue;
                    if (hub == null || a.Sequence.Next.Length > hub.Sequence.Next.Length) hub = a;
                }
                if (hub == null || fall == null)
                {
                    Console.WriteLine(name.PadRight(36) + " skip (no hub or no fall to descend into)");
                    skipped++;
                    continue;
                }

                // Hub-selectable is what makes an animation a FLOOR animation here: the wall and ceiling
                // regions are deliberately unreachable from the hub, and they are full of upward velocities
                // that must not be touched. Weights come off the hub's own edges, which is how the landing
                // target is chosen the same way the emitter chooses it (the pet's most-used locomotion).
                var hubWeight = new Dictionary<int, int>();
                foreach (XmlData.NextNode n in hub.Sequence.Next)
                    if (n != null && !hubWeight.ContainsKey(n.Value)) hubWeight[n.Value] = n.Probability;

                XmlData.AnimationNode landRun = null;
                foreach (XmlData.AnimationNode a in all)
                {
                    if (a == null || a == hub || !hubWeight.ContainsKey(a.Id)) continue;
                    if (StartY(a) < 0 || StartX(a) == 0) continue;      // not a launcher, and it travels
                    if (landRun == null || hubWeight[a.Id] > hubWeight[landRun.Id]) landRun = a;
                }

                int arcedHere = 0, flattenedHere = 0;
                foreach (XmlData.AnimationNode a in all)
                {
                    if (a == null || !hubWeight.ContainsKey(a.Id) || StartY(a) >= 0) continue;
                    // A jump is the one floor animation emitted without a gravity node; anything else that
                    // rises and has one was never given the jump treatment in the first place.
                    if (a.Gravity != null) continue;

                    if (StartY(a) > PetEmitter.JumpMinLaunchY)
                    {
                        // Too weak to have been a jump. Flatten it: the rise goes, the sprites and the
                        // horizontal motion stay, gravity comes back, and the window underside (which only a
                        // jump can reach) goes with it.
                        SetXy(a.Start, StartX(a), 0);
                        SetXy(a.End, EndX(a), 0);
                        a.Gravity = new XmlData.HitNode
                        {
                            Next = new[] { new XmlData.NextNode { Value = fall.Id, Probability = 100, OnlyFlag = "none" } },
                        };
                        a.Border = new XmlData.HitNode { Next = WithoutOnly(a.Border, "window-bottom") };
                        flattenedHere++;
                        continue;
                    }

                    // Phase 1: re-arc. The repeat is chosen first, because the launch velocity has to be
                    // solved for the step count the sequence will actually declare. A jump has no mount, so its
                    // repeatfrom is 0 -- written once here and read back into both solvers, so the value the
                    // node carries is the value the arc was solved for.
                    int frames = a.Sequence != null && a.Sequence.Frame != null ? a.Sequence.Frame.Length : 0;
                    if (frames == 0) continue;
                    a.Sequence.RepeatFromFrame = 0;
                    int repeat = PetEmitter.JumpRepeatCount(frames, a.Sequence.RepeatFromFrame);
                    a.Sequence.RepeatCount = repeat.ToString(CultureInfo.InvariantCulture);
                    int steps = PetEmitter.JumpStepCount(frames, a.Sequence.RepeatFromFrame);
                    int interval = PetEmitter.JumpInterval(steps);
                    SetXy(a.Start, PetEmitter.ClampJumpVelX(StartX(a), steps), PetEmitter.SolveJumpLaunchY(steps));
                    SetXy(a.End, PetEmitter.ClampJumpVelX(EndX(a), steps), PetEmitter.JumpDescentY);
                    a.Start.Interval = interval.ToString(CultureInfo.InvariantCulture);
                    a.End.Interval = interval.ToString(CultureInfo.InvariantCulture);

                    // Phase 2: the descent.
                    a.Sequence.Next = new[] { new XmlData.NextNode { Value = fall.Id, Probability = 100, OnlyFlag = "none" } };

                    // Phase 3: the landing. Added to whatever border edges the pet already had, so the wall
                    // entry and the window edges keep working exactly as they did.
                    var border = new List<XmlData.NextNode>(WithoutOnly(a.Border, "taskbar"));
                    border.Add(new XmlData.NextNode { Value = a.Id, Probability = PetEmitter.LandRejumpWeight, OnlyFlag = "taskbar" });
                    if (landRun != null)
                        border.Add(new XmlData.NextNode { Value = landRun.Id, Probability = PetEmitter.LandRunWeight, OnlyFlag = "taskbar" });
                    a.Border = new XmlData.HitNode { Next = border.ToArray() };
                    arcedHere++;
                }

                // Stamped even when nothing changed: a pet with no upward animation already behaves the way
                // 1.3 says, and leaving it at 1.2 would make every future run re-examine it.
                root.Header.Version = PetEmitter.NextFormatVersionAfter(root.Header.Version);

                // A migration must not orphan an animation: the acceptance bar for a fresh conversion is
                // reachability, and rewriting a jump's only sequence exit is exactly the kind of edit that
                // could strand something. CommitMigratedPet proves that before it writes.
                string commitFailure;
                if (!CommitMigratedPet(path, root, out commitFailure))
                {
                    Console.Error.WriteLine(name.PadRight(36) + " " + commitFailure);
                    failures++;
                    continue;
                }
                petsChanged++; arced += arcedHere; flattened += flattenedHere;
                Console.WriteLine(name.PadRight(36) + " " + arcedHere + " jump(s) re-arced, " +
                    flattenedHere + " weak rise(s) flattened" +
                    (landRun != null && arcedHere > 0 ? "   lands into " + landRun.Name : ""));
            }

            Console.WriteLine();
            Console.WriteLine("pets " + pets.Count + "   changed " + petsChanged + "   jumps re-arced " + arced +
                "   weak rises flattened " + flattened + "   skipped " + skipped + "   failures " + failures);
            return failures == 0 ? 0 : 1;
        }

        /// <summary>
        /// Migration: let a wall climb and a ceiling walk CROSS the surface in one sequence.
        ///
        /// Numbers only, so no source skin is needed. A surface pose is identified the way the app identifies
        /// one: it has no &lt;gravity&gt; (that absence IS the cling) and it is NOT hub-selectable, which is the
        /// mechanism that stops a cling playing mid-screen.
        /// </summary>
        private static int Reclimb(string petsDirectory)
        {
            if (!Directory.Exists(petsDirectory)) { Console.Error.WriteLine("No such directory: " + petsDirectory); return 2; }

            List<string> pets = ConvertedPetDirectories(petsDirectory);
            if (pets.Count == 0) return 2;

            int petsChanged = 0, skipped = 0, failures = 0, retimed = 0, held = 0;
            foreach (string petDir in pets)
            {
                string name = Path.GetFileName(petDir);
                string path = Path.Combine(petDir, "animations.xml");

                XmlData.RootNode root;
                string error;
                if (!ShimejiEngine.TryValidate(File.ReadAllText(path, Encoding.UTF8), out root, out error))
                {
                    Console.WriteLine(name.PadRight(36) + " SKIP (invalid: " + error + ")");
                    skipped++;
                    continue;
                }
                // The hand-authored pets already do this properly -- yellow_sheep's walk_up repeats ~20000
                // times -- and re-timing one would replace an artist's pacing with a converter's.
                if (root.Header == null ||
                    !string.Equals(root.Header.Author, PetEmitter.ConvertedAuthor, StringComparison.Ordinal))
                {
                    Console.WriteLine(name.PadRight(36) + " skip (not converter output)");
                    skipped++;
                    continue;
                }
                if (!string.Equals(root.Header.Version, PetEmitter.ConvertedFormatVersionShortClimbs, StringComparison.Ordinal))
                {
                    Console.WriteLine(name.PadRight(36) + SkipOrStranded(root.Header.Version));
                    skipped++;
                    continue;
                }
                if (root.Animations == null || root.Animations.Animation == null)
                {
                    Console.WriteLine(name.PadRight(36) + " skip (no animations)");
                    skipped++;
                    continue;
                }

                XmlData.AnimationNode[] all = root.Animations.Animation;
                XmlData.AnimationNode hub = null;
                foreach (XmlData.AnimationNode a in all)
                {
                    if (a == null || a.Sequence == null || a.Sequence.Next == null) continue;
                    if (hub == null || a.Sequence.Next.Length > hub.Sequence.Next.Length) hub = a;
                }
                var hubSelectable = new HashSet<int>();
                if (hub != null)
                    foreach (XmlData.NextNode n in hub.Sequence.Next)
                        if (n != null) hubSelectable.Add(n.Value);

                int retimedHere = 0, heldHere = 0;
                foreach (XmlData.AnimationNode a in all)
                {
                    // No gravity AND not hub-selectable: a wall or ceiling pose. The magic names are
                    // hub-reachable or gravity-bearing in every emitted pet, so they fall out on their own,
                    // but `fall` is neither -- exclude it by name rather than by luck.
                    if (a == null || a.Gravity != null || hubSelectable.Contains(a.Id)) continue;
                    if (IsMagicName(a.Name)) continue;
                    if (a.Sequence == null || a.Sequence.Frame == null || a.Sequence.Frame.Length == 0) continue;

                    int sy = StartY(a), ey = EndY(a), sx = StartX(a), ex = EndX(a);
                    // ANY vertical motion crosses, not just upward: a DESCENDING wall pose is how a pet climbs
                    // back down, and leaving it short means descending 56px and rolling the same let-go dice.
                    bool vertical = sy != 0 || ey != 0;
                    bool horizontal = !vertical && (sx != 0 || ex != 0);
                    if (!vertical && !horizontal) { heldHere++; continue; }   // a static hold keeps its budget

                    // KEEP the repeatfrom the file carries and solve the reach around it. This rung used to
                    // write 0 on every surface pose while lengthening the repeat, so the rung that fixed reach
                    // was also the one that flattened a mount prefix -- and being "numbers only", it cannot know
                    // where a prefix ends (that needs the source skin's action blocks; the emitter reads them,
                    // this cannot). What it CAN do is leave a value the emitter or a hand set alone, and feed
                    // the solver the same value the node keeps, which is what preserves the reach guarantee:
                    // SurfaceRepeatForReach solves frames + (frames - repeatfrom) * repeat for the distance.
                    int frames = a.Sequence.Frame.Length;
                    int repeatFrom = Math.Max(0, Math.Min(frames - 1, a.Sequence.RepeatFromFrame));
                    a.Sequence.RepeatFromFrame = repeatFrom;
                    a.Sequence.RepeatCount = PetEmitter.SurfaceRepeatForReach(frames, repeatFrom)
                        .ToString(CultureInfo.InvariantCulture);
                    int step = PetEmitter.SurfaceStepPx;
                    if (vertical)
                    {
                        // Direction preserved, or every descent becomes a climb.
                        int direction = (sy != 0 ? sy : ey) < 0 ? -1 : 1;
                        SetXy(a.Start, 0, direction * step);
                        SetXy(a.End, 0, direction * step);
                    }
                    else
                    {
                        int direction = (sx != 0 ? sx : ex) < 0 ? -1 : 1;
                        SetXy(a.Start, direction * step, 0);
                        SetXy(a.End, direction * step, 0);
                    }
                    a.Start.Interval = PetEmitter.SurfaceStepIntervalMs.ToString(CultureInfo.InvariantCulture);
                    a.End.Interval = PetEmitter.SurfaceStepIntervalMs.ToString(CultureInfo.InvariantCulture);
                    retimedHere++;
                }

                root.Header.Version = PetEmitter.NextFormatVersionAfter(root.Header.Version);

                string commitFailure;
                if (!CommitMigratedPet(path, root, out commitFailure))
                {
                    Console.Error.WriteLine(name.PadRight(36) + " " + commitFailure);
                    failures++;
                    continue;
                }
                petsChanged++; retimed += retimedHere; held += heldHere;
                Console.WriteLine(name.PadRight(36) + " " + retimedHere + " crossing pose(s) retimed, " +
                    heldHere + " hold(s) left alone");
            }

            Console.WriteLine();
            Console.WriteLine("pets " + pets.Count + "   changed " + petsChanged + "   crossing poses retimed " +
                retimed + "   holds left alone " + held + "   skipped " + skipped + "   failures " + failures);
            return failures == 0 ? 0 : 1;
        }

        /// <summary>
        /// Migration: split the rest dwell by role. The previous pass (`restdwell`) shortened EVERY rest to
        /// ~1.2s, which cut the performances the user wants to watch (Sprawl, dangle-legs, eat-berry). This
        /// keeps the HUB brief (the return-to pose, so the pet does not loiter) and lengthens every other idle
        /// to 9-12s.
        ///
        /// The hub is the animation the pet fans out from -- the most-connected node -- which is exactly how
        /// the emitter and every other migration here identify it.
        /// </summary>
        private static int RestSplit(string petsDirectory)
        {
            if (!Directory.Exists(petsDirectory)) { Console.Error.WriteLine("No such directory: " + petsDirectory); return 2; }
            List<string> pets = ConvertedPetDirectories(petsDirectory);
            if (pets.Count == 0) return 2;

            int petsChanged = 0, skipped = 0, failures = 0, longer = 0;
            foreach (string petDir in pets)
            {
                string name = Path.GetFileName(petDir);
                string path = Path.Combine(petDir, "animations.xml");
                XmlData.RootNode root; string error;
                if (!ShimejiEngine.TryValidate(File.ReadAllText(path, Encoding.UTF8), out root, out error))
                { Console.WriteLine(name.PadRight(36) + " SKIP (invalid: " + error + ")"); skipped++; continue; }
                if (root.Header == null ||
                    !string.Equals(root.Header.Author, PetEmitter.ConvertedAuthor, StringComparison.Ordinal))
                { Console.WriteLine(name.PadRight(36) + " skip (not converter output)"); skipped++; continue; }
                // 0.5 AND 0.6, because this migration REPLACED restdwell rather than following it. It sets
                // an absolute dwell per ROLE instead of adjusting whatever is there, so it is correct from
                // either: 0.5 has long rests, 0.6 has uniformly short ones. A 0.5 pet no longer has to pass
                // through the 0.6 over-correction to get here, which is what stranded it when restdwell
                // stamped the latest version and this migration then skipped it.
                if (!string.Equals(root.Header.Version, PetEmitter.ConvertedFormatVersionFlatRests, StringComparison.Ordinal) &&
                    !string.Equals(root.Header.Version, PetEmitter.ConvertedFormatVersionLongRests, StringComparison.Ordinal))
                { Console.WriteLine(name.PadRight(36) + SkipOrStranded(root.Header.Version)); skipped++; continue; }
                if (root.Animations == null || root.Animations.Animation == null)
                { Console.WriteLine(name.PadRight(36) + " skip (no animations)"); skipped++; continue; }

                XmlData.AnimationNode hub = null;
                foreach (XmlData.AnimationNode a in root.Animations.Animation)
                {
                    if (a == null || a.Sequence == null || a.Sequence.Next == null) continue;
                    if (hub == null || a.Sequence.Next.Length > hub.Sequence.Next.Length) hub = a;
                }
                int hubId = hub != null ? hub.Id : -1;

                int here = 0;
                foreach (XmlData.AnimationNode a in root.Animations.Animation)
                {
                    if (a == null || a.Gravity == null || IsMagicName(a.Name)) continue;
                    if (StartX(a) != 0 || StartY(a) != 0 || EndX(a) != 0 || EndY(a) != 0) continue;   // idle only
                    if (a.Sequence == null || a.Sequence.Frame == null || a.Sequence.Frame.Length == 0) continue;

                    int target = a.Id == hubId ? PetEmitter.HubDwellTargetMs : PetEmitter.RestDwellTargetMs;
                    int frames = a.Sequence.Frame.Length;
                    a.Sequence.RepeatFromFrame = 0;
                    if (frames == 1)
                    {
                        int interval, repeat;
                        PetEmitter.SingleFrameRestTiming(target, out interval, out repeat);
                        a.Start.Interval = interval.ToString(CultureInfo.InvariantCulture);
                        a.End.Interval = interval.ToString(CultureInfo.InvariantCulture);
                        a.Sequence.RepeatCount = repeat.ToString(CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        int i0 = Math.Min(ParseCoord(a.Start.Interval), PetEmitter.RestIntervalCapMs);
                        int iN = Math.Min(ParseCoord(a.End.Interval), PetEmitter.RestIntervalCapMs);
                        if (i0 < 1) i0 = PetEmitter.RestIntervalCapMs;
                        if (iN < 1) iN = i0;
                        a.Start.Interval = i0.ToString(CultureInfo.InvariantCulture);
                        a.End.Interval = iN.ToString(CultureInfo.InvariantCulture);
                        int passMs = frames * ((i0 + iN) / 2);
                        a.Sequence.RepeatCount = PetEmitter.RepeatCountForBudget(passMs, target, PetEmitter.MaxRestRepeatCount)
                            .ToString(CultureInfo.InvariantCulture);
                    }
                    if (a.Id != hubId) here++;
                }

                root.Header.Version = PetEmitter.NextFormatVersionAfter(root.Header.Version);
                string commitFailure;
                if (!CommitMigratedPet(path, root, out commitFailure))
                { Console.Error.WriteLine(name.PadRight(36) + " " + commitFailure); failures++; continue; }
                petsChanged++; longer += here;
                Console.WriteLine(name.PadRight(36) + " hub brief, " + here + " performance(s) lengthened");
            }
            Console.WriteLine();
            Console.WriteLine("pets " + pets.Count + "   changed " + petsChanged + "   performances lengthened " +
                longer + "   skipped " + skipped + "   failures " + failures);
            return failures == 0 ? 0 : 1;
        }

        /// <summary>
        /// Migration: drop sprite cells that are byte-identical to another cell, re-grid the sheet, and
        /// renumber every &lt;frame&gt; to point at the survivor.
        ///
        /// The sheet builder deduped poses by image NAME (ShimejiPose.FrameKey is image + anchor), so a skin
        /// that ships the same picture under two filenames got two cells. Both causes are real in the corpus:
        /// an Android-Shimeji template that duplicates sprite files, and a reversed sequence (brq51bkr's
        /// `descend` is its `climb` frame-for-frame backwards) which needs no new cells at all because
        /// &lt;sequence&gt; already takes an arbitrary frame list.
        ///
        /// Pixels only: no animation, timing, weight or transition is touched, and the pet must render the
        /// exact same images in the exact same order afterwards. That is asserted rather than assumed, by
        /// re-slicing the NEW sheet and comparing each frame to the OLD cell it replaced -- a regrid that
        /// pasted a cell one row off would otherwise corrupt art silently.
        /// </summary>
        private static int Dedupe(string petsDirectory)
        {
            if (!Directory.Exists(petsDirectory)) { Console.Error.WriteLine("No such directory: " + petsDirectory); return 2; }
            List<string> pets = ConvertedPetDirectories(petsDirectory);
            if (pets.Count == 0) return 2;

            int petsChanged = 0, skipped = 0, failures = 0, cellsDropped = 0, stamped = 0;
            long bytesBefore = 0, bytesAfter = 0;
            foreach (string petDir in pets)
            {
                string name = Path.GetFileName(petDir);
                string path = Path.Combine(petDir, "animations.xml");
                XmlData.RootNode root; string error;
                if (!ShimejiEngine.TryValidate(File.ReadAllText(path, Encoding.UTF8), out root, out error))
                { Console.WriteLine(name.PadRight(36) + " SKIP (invalid: " + error + ")"); skipped++; continue; }
                if (root.Header == null ||
                    !string.Equals(root.Header.Author, PetEmitter.ConvertedAuthor, StringComparison.Ordinal))
                { Console.WriteLine(name.PadRight(36) + " skip (not converter output)"); skipped++; continue; }
                if (!string.Equals(root.Header.Version, PetEmitter.ConvertedFormatVersionDuplicateCells, StringComparison.Ordinal))
                { Console.WriteLine(name.PadRight(36) + SkipOrStranded(root.Header.Version)); skipped++; continue; }
                if (root.Image == null || string.IsNullOrEmpty(root.Image.Png) ||
                    root.Animations == null || root.Animations.Animation == null)
                { Console.WriteLine(name.PadRight(36) + " skip (no sheet or no animations)"); skipped++; continue; }

                // A pet with nothing to dedupe must STILL advance to the next format, or it can never
                // reach `undirect`: the version marks "this pet has been through the pass", not "this pass
                // changed it". Missing that stranded 3g8t9v4e, which has no duplicate cells and 8 names that
                // wanted renaming.
                string report;
                int dropped;
                DedupeOutcome outcome = DedupeSheet(root, out report, out dropped);
                if (outcome == DedupeOutcome.Failed)
                { Console.Error.WriteLine(name.PadRight(36) + " " + report); failures++; continue; }

                root.Header.Version = PetEmitter.NextFormatVersionAfter(root.Header.Version);
                long before = new FileInfo(path).Length;
                string commitFailure;
                if (!CommitMigratedPet(path, root, out commitFailure))
                { Console.Error.WriteLine(name.PadRight(36) + " " + commitFailure); failures++; continue; }
                long after = new FileInfo(path).Length;
                if (outcome == DedupeOutcome.Changed)
                {
                    bytesBefore += before; bytesAfter += after;
                    petsChanged++; cellsDropped += dropped;
                    Console.WriteLine(name.PadRight(36) + " " + report +
                        "   " + (before / 1024) + "KB -> " + (after / 1024) + "KB");
                }
                else
                {
                    stamped++;
                    Console.WriteLine(name.PadRight(36) + " " + report);
                }
            }
            Console.WriteLine();
            Console.WriteLine("pets " + pets.Count + "   changed " + petsChanged + "   cells dropped " + cellsDropped +
                "   already lean " + stamped + "   skipped " + skipped + "   failures " + failures);
            if (bytesBefore > 0)
                Console.WriteLine("xml " + (bytesBefore / 1024) + "KB -> " + (bytesAfter / 1024) + "KB   saved " +
                    ((bytesBefore - bytesAfter) / 1024) + "KB (" +
                    (100.0 * (bytesBefore - bytesAfter) / bytesBefore).ToString("F1", CultureInfo.InvariantCulture) + "%)");
            return failures == 0 ? 0 : 1;
        }

        /// <summary>
        /// Rewrite one pet's sheet in place with duplicate cells removed. False when there is nothing to do
        /// or the result would not actually be smaller, with the reason in <paramref name="report"/>.
        /// </summary>
        private enum DedupeOutcome { Changed, Unchanged, Failed }

        private static DedupeOutcome DedupeSheet(XmlData.RootNode root, out string report, out int dropped)
        {
            report = null;
            dropped = 0;
            int tilesX = root.Image.TilesX, tilesY = root.Image.TilesY;
            if (tilesX < 1 || tilesY < 1) { report = "no change (degenerate grid)"; return DedupeOutcome.Unchanged; }

            byte[] originalPng;
            try { originalPng = Convert.FromBase64String(root.Image.Png); }
            catch (FormatException) { report = "no change (sheet is not valid base64)"; return DedupeOutcome.Unchanged; }

            using (var msIn = new MemoryStream(originalPng))
            using (var decoded = new System.Drawing.Bitmap(msIn))
            {
                int total = tilesX * tilesY;
                int cw = decoded.Width / tilesX, ch = decoded.Height / tilesY;
                if (cw < 1 || ch < 1) { report = "no change (cell smaller than a pixel)"; return DedupeOutcome.Unchanged; }

                // Canonical cell per distinct content, in first-appearance order so the surviving indices
                // stay close to the originals and a diff of the XML remains readable.
                var canonical = new Dictionary<string, int>(StringComparer.Ordinal);
                var map = new int[total];
                var survivors = new List<int>();
                var sourceHash = new string[total];   // kept: the verification pass below needs these again
                for (int i = 0; i < total; i++)
                {
                    string hash = CellHash(decoded, i, tilesX, cw, ch);
                    sourceHash[i] = hash;
                    int owner;
                    if (canonical.TryGetValue(hash, out owner)) { map[i] = owner; continue; }
                    canonical[hash] = survivors.Count;
                    map[i] = survivors.Count;
                    survivors.Add(i);
                }
                if (survivors.Count == total) { report = "no change (no duplicate cells)"; return DedupeOutcome.Unchanged; }

                int newTilesX = (int)Math.Ceiling(Math.Sqrt(survivors.Count));
                int newTilesY = (int)Math.Ceiling((double)survivors.Count / newTilesX);

                byte[] newPng;
                using (var packed = new System.Drawing.Bitmap(
                    newTilesX * cw, newTilesY * ch, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    // Copy RAW PIXELS rather than Graphics.DrawImage. A 1:1 blit still goes through GDI+
                    // resampling -- the default InterpolationMode is bilinear -- so DrawImage altered edge
                    // pixels and the render-equivalence check below rejected every pet in the corpus. A row
                    // copy is exact by construction, and faster.
                    PackCells(decoded, packed, survivors, tilesX, newTilesX, cw, ch,
                        string.Equals(root.Image.Transparency, "Magenta", StringComparison.OrdinalIgnoreCase));

                    using (var msOut = new MemoryStream())
                    {
                        packed.Save(msOut, System.Drawing.Imaging.ImageFormat.Png);
                        newPng = msOut.ToArray();
                    }

                    // Re-grid can COMPRESS WORSE than the original: gengar came out 1KB bigger, because PNG
                    // filtering works on scanlines and the new layout puts different neighbours side by side.
                    // Dropping cells is only worth doing when it actually wins.
                    if (newPng.Length >= originalPng.Length)
                    {
                        int delta = newPng.Length - originalPng.Length;
                        report = "no change (" + (total - survivors.Count) + " duplicate cell(s), but the re-grid " +
                            (delta == 0
                                ? "saves nothing -- they are blank cells, so the grid does not shrink)"
                                : "is " + delta + " bytes BIGGER)");
                        return DedupeOutcome.Unchanged;
                    }

                    // Prove the pet still renders the same pictures in the same order, against the packed
                    // sheet actually produced rather than against the map that was supposed to produce it.
                    // Same comparison, each side hashed once instead of once per FRAME that references
                    // it. The source hashes were computed in the survivor pass; the packed side has one
                    // distinct cell per survivor, so a frame that reuses a cell reuses its hash too.
                    var packedHash = new string[survivors.Count];
                    foreach (XmlData.AnimationNode a in root.Animations.Animation)
                    {
                        if (a == null || a.Sequence == null || a.Sequence.Frame == null) continue;
                        foreach (int f in a.Sequence.Frame)
                        {
                            if (f < 0 || f >= total) { report = "FAIL (frame " + f + " is outside the sheet)"; return DedupeOutcome.Failed; }
                            int slot = map[f];
                            if (packedHash[slot] == null)
                                packedHash[slot] = CellHash(packed, slot, newTilesX, cw, ch);
                            if (!sourceHash[f].Equals(packedHash[slot], StringComparison.Ordinal))
                            {
                                report = "FAIL (frame " + f + " would render different art after the re-grid)";
                                return DedupeOutcome.Failed;
                            }
                        }
                    }
                }

                foreach (XmlData.AnimationNode a in root.Animations.Animation)
                {
                    if (a == null || a.Sequence == null || a.Sequence.Frame == null) continue;
                    for (int i = 0; i < a.Sequence.Frame.Length; i++)
                        a.Sequence.Frame[i] = map[a.Sequence.Frame[i]];
                }

                root.Image.TilesX = newTilesX;
                root.Image.TilesY = newTilesY;
                root.Image.Png = Convert.ToBase64String(newPng);
                dropped = total - survivors.Count;
                report = dropped + " of " + total + " cells were duplicates";
                return DedupeOutcome.Changed;
            }
        }

        /// <summary>
        /// Copy the surviving cells into the packed sheet, pixel for pixel.
        ///
        /// Tail cells past the last survivor are never referenced by any frame, but they are filled the way
        /// the pet DECLARES its transparency rather than left to chance: a keyed pet needs magenta there, an
        /// alpha pet needs zeroes (which is already a new Bitmap's state, so the fill only runs when keyed).
        /// </summary>
        private static void PackCells(System.Drawing.Bitmap source, System.Drawing.Bitmap target,
            List<int> survivors, int srcTilesX, int dstTilesX, int cw, int ch, bool keyed)
        {
            const System.Drawing.Imaging.PixelFormat Fmt = System.Drawing.Imaging.PixelFormat.Format32bppArgb;
            System.Drawing.Imaging.BitmapData src = source.LockBits(
                new System.Drawing.Rectangle(0, 0, source.Width, source.Height),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, Fmt);
            try
            {
                System.Drawing.Imaging.BitmapData dst = target.LockBits(
                    new System.Drawing.Rectangle(0, 0, target.Width, target.Height),
                    System.Drawing.Imaging.ImageLockMode.WriteOnly, Fmt);
                try
                {
                    var row = new byte[cw * 4];
                    if (keyed)
                    {
                        var fill = new byte[dst.Stride];                    // BGRA little-endian: magenta, opaque
                        for (int i = 0; i + 3 < fill.Length; i += 4)
                        { fill[i] = 255; fill[i + 1] = 0; fill[i + 2] = 255; fill[i + 3] = 255; }
                        for (int y = 0; y < target.Height; y++)
                            System.Runtime.InteropServices.Marshal.Copy(fill, 0, dst.Scan0 + y * dst.Stride, fill.Length);
                    }
                    for (int k = 0; k < survivors.Count; k++)
                    {
                        int s = survivors[k];
                        int sx = (s % srcTilesX) * cw, sy = (s / srcTilesX) * ch;
                        int dx = (k % dstTilesX) * cw, dy = (k / dstTilesX) * ch;
                        for (int y = 0; y < ch; y++)
                        {
                            System.Runtime.InteropServices.Marshal.Copy(
                                src.Scan0 + (sy + y) * src.Stride + sx * 4, row, 0, row.Length);
                            System.Runtime.InteropServices.Marshal.Copy(
                                row, 0, dst.Scan0 + (dy + y) * dst.Stride + dx * 4, row.Length);
                        }
                    }
                }
                finally { target.UnlockBits(dst); }
            }
            finally { source.UnlockBits(src); }
        }

        /// <summary>SHA-256 of one cell's raw pixels, read row by row so the sheet's stride padding never
        /// makes two identical pictures hash differently.</summary>
        private static string CellHash(System.Drawing.Bitmap sheet, int index, int tilesX, int cw, int ch)
        {
            var rect = new System.Drawing.Rectangle((index % tilesX) * cw, (index / tilesX) * ch, cw, ch);
            System.Drawing.Imaging.BitmapData data = sheet.LockBits(
                rect, System.Drawing.Imaging.ImageLockMode.ReadOnly,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[cw * 4];
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    for (int y = 0; y < ch; y++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(
                            data.Scan0 + y * data.Stride, row, 0, row.Length);
                        sha.TransformBlock(row, 0, row.Length, null, 0);
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    return BitConverter.ToString(sha.Hash);
                }
            }
            finally { sheet.UnlockBits(data); }
        }

        /// <summary>
        /// Migration: drop the `_left` / `_right` suffix from action names.
        ///
        /// A converted pet keeps ONE copy of each mirrored pair and flips its entire sheet on
        /// `&lt;action&gt;flip&lt;/action&gt;`, so `walk_left` already walks both ways and the suffix reads as
        /// a restriction that does not exist. The maintainer hit this directly: looking at a reachability map
        /// of `_left` names and asking where `walk_right` went.
        ///
        /// Names only -- no frame, timing, weight or transition changes. The rules that make a rename unsafe
        /// live in <see cref="PetEmitter.UndirectNames"/> so the emitter and this migration cannot drift.
        /// </summary>
        private static int Undirect(string petsDirectory)
        {
            if (!Directory.Exists(petsDirectory)) { Console.Error.WriteLine("No such directory: " + petsDirectory); return 2; }
            List<string> pets = ConvertedPetDirectories(petsDirectory);
            if (pets.Count == 0) return 2;

            int petsChanged = 0, skipped = 0, failures = 0, renamed = 0, refused = 0;
            foreach (string petDir in pets)
            {
                string name = Path.GetFileName(petDir);
                string path = Path.Combine(petDir, "animations.xml");
                XmlData.RootNode root; string error;
                if (!ShimejiEngine.TryValidate(File.ReadAllText(path, Encoding.UTF8), out root, out error))
                { Console.WriteLine(name.PadRight(36) + " SKIP (invalid: " + error + ")"); skipped++; continue; }
                if (root.Header == null ||
                    !string.Equals(root.Header.Author, PetEmitter.ConvertedAuthor, StringComparison.Ordinal))
                { Console.WriteLine(name.PadRight(36) + " skip (not converter output)"); skipped++; continue; }
                if (!string.Equals(root.Header.Version, PetEmitter.ConvertedFormatVersionDirectionalNames, StringComparison.Ordinal))
                { Console.WriteLine(name.PadRight(36) + SkipOrStranded(root.Header.Version)); skipped++; continue; }
                if (root.Animations == null || root.Animations.Animation == null)
                { Console.WriteLine(name.PadRight(36) + " skip (no animations)"); skipped++; continue; }

                var names = new List<string>();
                foreach (XmlData.AnimationNode a in root.Animations.Animation)
                    if (a != null) names.Add(a.Name ?? "");
                Dictionary<string, string> map = PetEmitter.UndirectNames(names);

                int couldHaveRenamed = 0;
                foreach (string n in names)
                    if (n.EndsWith("_left", StringComparison.OrdinalIgnoreCase) ||
                        n.EndsWith("_right", StringComparison.OrdinalIgnoreCase)) couldHaveRenamed++;
                refused += couldHaveRenamed - map.Count;

                // NOTHING TO RENAME IS NOT NOTHING TO DO. The version records the standard a pet MEETS, not
                // whether this run edited it: a pet that never had a _left/_right name already satisfies the
                // rung this migration exists to reach. Bailing here left it one rung short, and the next
                // migration -- which gates on that rung -- then skipped it for ever. Falling through stamps
                // the rung and re-validates, which is the same safety the renaming path gets.
                // AND THERE IS NO "already at that format" BAIL HERE, deliberately. One used to sit at
                // this line, copied from `reloop`, and no input could reach it: the gate above admits
                // only ConvertedFormatVersionDirectionalNames ("0.8") and NextFormatVersionAfter("0.8")
                // is "1.0", so the equality it tested was false for every pet this verb accepts and its
                // skip message could never print. reloop's copy IS reachable, because reloop's gate also
                // admits ConvertedFormatVersion -- which is what made this a copy-paste divergence.
                // Always falling through is what the paragraph above asks for.

                foreach (XmlData.AnimationNode a in root.Animations.Animation)
                {
                    if (a == null || a.Name == null) continue;
                    string renamedTo;
                    if (map.TryGetValue(a.Name, out renamedTo)) a.Name = renamedTo;
                }

                root.Header.Version = PetEmitter.NextFormatVersionAfter(root.Header.Version);
                string commitFailure;
                if (!CommitMigratedPet(path, root, out commitFailure))
                { Console.Error.WriteLine(name.PadRight(36) + " " + commitFailure); failures++; continue; }
                petsChanged++; renamed += map.Count;
                Console.WriteLine(name.PadRight(36) + " renamed " + map.Count + " of " + names.Count);
            }
            Console.WriteLine();
            Console.WriteLine("pets " + pets.Count + "   changed " + petsChanged + "   renamed " + renamed +
                "   refused " + refused + "   skipped " + skipped + "   failures " + failures);
            return failures == 0 ? 0 : 1;
        }

        /// <summary>
        /// An action-name -&gt; Type census taken across a CORPUS of source skins, used to answer names the
        /// bundled conf has never heard of.
        ///
        /// Why a census and not a per-pet lookup: matching a converted pet back to its source archive by
        /// title resolved only 7 of the 25 pets that still carried an unresolved self-loop, and a WRONG match
        /// is worse than none, because it applies another skin's intent with full confidence. A census needs
        /// no mapping. It answers a different and answerable question: across every conf in the corpus, is
        /// this NAME ever declared as anything other than one Type?
        ///
        /// Unanimity is the whole guard. A name the corpus disagrees with itself about is not evidence of
        /// anything and is left alone -- `jump` is Sequence in 28 of 29 confs and Move in the other, `crawl`
        /// splits 7/13, and acting on a majority would be guessing with extra steps.
        ///
        /// Parsed with <see cref="ShimejiParser.ParseActionsXml"/> rather than a regex, so the engine's own
        /// vocabulary handling applies and a Japanese conf's Types are read as the same data as an English
        /// one's: 固定 canonicalises to Animate (ShimejiParser's alias table), so the original Japanese stock
        /// conf and its English translation agree on 転ぶ / Tripping. (ISSUES-post-1.0.0.md retracted the
        /// earlier "固定 is Stay" reading; this paragraph kept repeating it, F422.) Names are NOT canonicalised,
        /// so a Japanese conf settles Japanese-named actions only: 転ぶ never merges with "Tripping" here.
        /// </summary>
        private static Dictionary<string, string> CorpusCensus(string bundlesDirectory, out int confs, out int skipped, out int disputed)
        {
            var seen = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            confs = 0; skipped = 0; disputed = 0;

            var archives = new List<string>(Directory.GetFiles(bundlesDirectory, "*.zip", SearchOption.AllDirectories));
            archives.Sort(StringComparer.OrdinalIgnoreCase);
            Console.WriteLine("census: scanning " + archives.Count + " archive(s) under " + bundlesDirectory);

            foreach (string archive in archives)
            {
                try
                {
                    using (var zip = System.IO.Compression.ZipFile.OpenRead(archive))
                    {
                        foreach (System.IO.Compression.ZipArchiveEntry entry in zip.Entries)
                        {
                            string leaf = Path.GetFileName(entry.FullName);
                            if (leaf.Length == 0 || !leaf.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
                            // Every leaf the parser's own accepted set names (actions.xml, 動作.xml, one.xml,
                            // 1.xml -- ShimejiParser.ActionsFileNames, the one declaration, RA-385), and the
                            // substring test this census always had, so an "actions-old.xml" it used to count
                            // still counts and nothing it parsed before is lost.
                            if (!ShimejiParser.IsActionsFileName(leaf) &&
                                leaf.IndexOf("action", StringComparison.OrdinalIgnoreCase) < 0 &&
                                leaf.IndexOf("動作", StringComparison.Ordinal) < 0) continue;
                            if (entry.Length > 4 * 1024 * 1024) { skipped++; continue; }

                            string text;
                            try
                            {
                                using (Stream s = entry.Open())
                                using (var reader = new StreamReader(s, Encoding.UTF8, true))
                                    text = reader.ReadToEnd();
                            }
                            catch (Exception) { skipped++; continue; }

                            ShimejiConfig parsed;
                            try { parsed = ShimejiParser.ParseActionsXml(text); }
                            catch (Exception) { skipped++; continue; }
                            confs++;
                            foreach (ShimejiAction act in parsed.Actions)
                            {
                                if (act == null || string.IsNullOrEmpty(act.Name) || string.IsNullOrEmpty(act.Type)) continue;
                                Dictionary<string, int> byType;
                                if (!seen.TryGetValue(act.Name, out byType))
                                { byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); seen[act.Name] = byType; }
                                byType[act.Type] = (byType.ContainsKey(act.Type) ? byType[act.Type] : 0) + 1;
                            }
                        }
                    }
                }
                catch (Exception) { skipped++; }
            }

            var census = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, Dictionary<string, int>> kv in seen)
            {
                if (kv.Value.Count != 1) { disputed++; continue; }
                foreach (KeyValuePair<string, int> only in kv.Value) census[kv.Key] = only.Key;
            }
            return census;
        }

        /// <summary>
        /// Migration: stop a performance that merely TRAVELS from looping on itself.
        ///
        /// Reported from a real desktop 2026-09-22 as a companion getting stuck tripping -- the same short
        /// stumble replaying several times in a row. The emitter classified locomotion by velocity alone, and
        /// a trip moves the pet along the ground, so it was handed the walk's edge set: "65% do it again, 35%
        /// re-decide". That is 2.9 plays on average and five or more in 18% of runs.
        ///
        /// A migration rather than a re-conversion, for the reason `rejump` gives: no new sprite FRAME is
        /// involved, only edges. It is also the only route available -- the source skins are not on disk, and
        /// re-converting would regenerate 31 sprite sheets to produce identical pixels while wiping Hornet's
        /// hand-edited fall/Grapple3 frame swap.
        ///
        /// HOW IT KNOWS, without the source. The emitted XML cannot be re-judged by velocity, because velocity
        /// is exactly the signal that was wrong. What it does carry is the source's ACTION NAME, and the
        /// bundled Shimeji-EE conf declares a Type for each of those names -- the source author's own
        /// statement of intent, which is what <see cref="PetEmitter"/> now reads. So the type table comes from
        /// <see cref="ShimejiParser.ParseBundledConf"/>, never from a list written out here: a hardcoded
        /// "Tripping and Bouncing" would be a guess that silently rots the next time the conf changes.
        ///
        /// It therefore runs DEGRADED by construction, and says so on every run. A skin that shipped its own
        /// conf can use names the bundled one has never heard of, and for those the migration has no source
        /// intent to read and leaves them exactly as they are. Those names are PRINTED rather than passed over
        /// in silence, because an unfixed loop that nobody is told about is the same defect reported again in
        /// a month. Measured over the 31 converted pets that shipped when this was written (2026-09-22): 25
        /// self-loops resolve to Animate and are corrected, 186 resolve to Move or Stay and are correctly left
        /// alone (walk, run, dash, the climbs, the grabs -- those loops are the point), and 96 cannot be
        /// resolved by name.
        ///
        /// The three consequences below are the three things `loco` gates in BuildAnimation, and they have to
        /// move together or this output would not match a fresh conversion.
        /// </summary>
        private static int Reloop(string petsDirectory, string bundlesDirectory)
        {
            if (!Directory.Exists(petsDirectory)) { Console.Error.WriteLine("No such directory: " + petsDirectory); return 2; }
            List<string> pets = ConvertedPetDirectories(petsDirectory);
            if (pets.Count == 0) return 2;

            // The source's own Type declarations, read from the bundled conf rather than restated here.
            var declared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (ShimejiAction act in ShimejiParser.ParseBundledConf().Actions)
                if (act != null && !string.IsNullOrEmpty(act.Name) && !declared.ContainsKey(act.Name))
                    declared[act.Name] = act.Type ?? "";
            if (declared.Count == 0)
            {
                Console.Error.WriteLine("The bundled conf declared no actions, so nothing can be classified.");
                return 2;
            }
            int baseNames = declared.Count;

            // The corpus, when one is offered. The bundled conf stays AUTHORITATIVE: it is the conf these
            // pets were actually converted against, so a corpus majority must never overrule it.
            int censusConfs = 0, censusSkipped = 0, censusDisputed = 0, censusAdded = 0;
            bool haveCorpus = !string.IsNullOrEmpty(bundlesDirectory);
            if (haveCorpus)
            {
                if (!Directory.Exists(bundlesDirectory))
                { Console.Error.WriteLine("No such bundles directory: " + bundlesDirectory); return 2; }
                Dictionary<string, string> census = CorpusCensus(bundlesDirectory, out censusConfs, out censusSkipped, out censusDisputed);
                foreach (KeyValuePair<string, string> kv in census)
                    if (!declared.ContainsKey(kv.Key)) { declared[kv.Key] = kv.Value; censusAdded++; }
                Console.WriteLine("census: " + censusConfs + " conf(s) parsed, " + censusSkipped + " skipped, " +
                    censusDisputed + " name(s) the corpus disputes (left unresolvable), " + censusAdded +
                    " name(s) added to the " + baseNames + " the bundled conf declares");
            }
            else
            {
                Console.WriteLine("census: none offered, so only the " + baseNames +
                    " names in the bundled conf can be classified (pass a bundles directory to widen this)");
            }
            Console.WriteLine();

            int petsChanged = 0, skipped = 0, failures = 0, fixedLoops = 0;
            int unloopedTotal = 0, deflatedTotal = 0;
            var unresolved = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (string petDir in pets)
            {
                string name = Path.GetFileName(petDir);
                string path = Path.Combine(petDir, "animations.xml");
                // Whether the file on disk starts with a UTF-8 BOM. The shipped pets have one and a fresh
                // conversion does not, so writing the emitter's own encoding unconditionally would strip 3
                // bytes from every pet it touches -- a content change on line 1 of 24 files that has nothing
                // to do with a trip looping, buried under the change that does. git normalises the CRLF this
                // writer also introduces (.gitattributes: `* text=auto eol=lf`), but it does not normalise a
                // BOM, so that one has to be preserved here.
                // (the detection itself now lives in WritePetXmlPreservingEncoding, shared by every migration verb)
                // And the line endings, for a sharper reason than tidiness. `catalog.json` records a sha256
                // of each companion's animations.xml as SERVED from raw.githubusercontent, which is the
                // committed blob, and .gitattributes normalises that to LF. The serializer emits CRLF. Write
                // CRLF into an LF working tree and every byte of the file differs from the bytes the
                // catalog will be asked to describe, so the catalog is regenerated against a file nobody
                // will ever download. Match what was there and the two agree by construction.

                XmlData.RootNode root; string error;
                if (!ShimejiEngine.TryValidate(File.ReadAllText(path, Encoding.UTF8), out root, out error))
                { Console.WriteLine(name.PadRight(36) + " SKIP (invalid: " + error + ")"); skipped++; continue; }
                if (root.Header == null ||
                    !string.Equals(root.Header.Author, PetEmitter.ConvertedAuthor, StringComparison.Ordinal))
                { Console.WriteLine(name.PadRight(36) + " skip (not converter output)"); skipped++; continue; }
                // Unlike its siblings, this migration does NOT gate on one exact version, and the reason is
                // specific to it: how much it can repair depends on an external corpus of source skins that
                // the repo does not contain. A one-shot version gate would mean the first run, with whatever
                // corpus happened to be on hand, permanently locked out a better one. So it accepts any
                // version it understands and re-reads them all. Idempotence comes from the WRITE instead:
                // a pet with nothing left to fix falls out at `fixedHere == 0` and is never rewritten, so a
                // second run with the same corpus changes no bytes, and a run with a wider one does more.
                // Through SkipOrStranded like every other version-gated verb (RA-368): this line used to say
                // "not one this migration understands" about 1.1 -- the very version reloop stamps -- so a
                // re-run with a wider corpus on a half-migrated tree told the owner the tool did not understand
                // its own output and pointed nowhere. SkipOrStranded names `reground` for 1.1.
                if (!string.Equals(root.Header.Version, PetEmitter.ConvertedFormatVersionSelfLoopingIdles, StringComparison.Ordinal) &&
                    !string.Equals(root.Header.Version, PetEmitter.ConvertedFormatVersion, StringComparison.Ordinal))
                { Console.WriteLine(name.PadRight(36) + SkipOrStranded(root.Header.Version)); skipped++; continue; }
                if (root.Animations == null || root.Animations.Animation == null)
                { Console.WriteLine(name.PadRight(36) + " skip (no animations)"); skipped++; continue; }

                // The hub is the animation with the most outgoing edges, which is how `rejump` finds it too.
                XmlData.AnimationNode hub = null;
                foreach (XmlData.AnimationNode a in root.Animations.Animation)
                {
                    if (a == null || a.Sequence == null || a.Sequence.Next == null) continue;
                    if (hub == null || a.Sequence.Next.Length > hub.Sequence.Next.Length) hub = a;
                }
                if (hub == null)
                { Console.WriteLine(name.PadRight(36) + " skip (no hub to return to)"); skipped++; continue; }

                int fixedHere = 0, unloopedHere = 0, deflatedHere = 0;
                foreach (XmlData.AnimationNode a in root.Animations.Animation)
                {
                    if (a == null || a == hub || a.Sequence == null || a.Sequence.Next == null) continue;

                    bool loopsOnItself = false;
                    foreach (XmlData.NextNode n in a.Sequence.Next)
                        if (n != null && n.Value == a.Id) loopsOnItself = true;
                    bool inflated = ParseCoord(a.Sequence.RepeatCount) != 0;
                    // A performance can be wrong in EITHER of two ways, and the first version of this
                    // migration only looked for the first. `Bouncing` on Hornet re-entered nothing -- its
                    // one edge already went to the hub -- and still played two frames for eleven seconds,
                    // because `restsplit` gave it a 9-12s idle dwell. Reported from a real desktop
                    // 2026-09-22 as a two-frame juggle that was NOT the trip, after the trip was fixed.
                    if (!loopsOnItself && !inflated) continue;

                    string type;
                    if (a.Name == null || !declared.TryGetValue(a.Name, out type))
                    {
                        string key = a.Name ?? "(unnamed)";
                        unresolved[key] = (unresolved.ContainsKey(key) ? unresolved[key] : 0) + 1;
                        continue;
                    }
                    // Move and Stay keep BOTH their loops and their repeat counts: a walk repeating is a
                    // walk, a wall grab holding is the hold, and a Stay's dwell is the whole point of
                    // `restsplit`. Only Animate is a one-shot. MEASURED against a fresh conversion of the
                    // Hornet bundle with the fixed emitter: all 10 of its Animate animations come out at
                    // repeat 0 with no exceptions, while Move keeps 4-20 and Stay keeps 1-11. The magic
                    // animations (fall, drag, kill, sync) are not in any source conf, so they never resolve
                    // here and their own repeat counts -- 20, 240, 3 -- are left alone.
                    if (!string.Equals(type, "Animate", StringComparison.OrdinalIgnoreCase)) continue;

                    if (loopsOnItself)
                    {
                        // The edge that caused the first report: play once, then hand back to the hub.
                        a.Sequence.Next = new[] { new XmlData.NextNode { Value = hub.Id, Probability = 100, OnlyFlag = "none" } };
                        // The border set is locomotion's -- turn at the edge, grab a wall, grip a window
                        // side. A trip reaching the screen edge should finish and return, not start climbing.
                        a.Border = null;
                        unloopedHere++;
                    }
                    if (inflated)
                    {
                        a.Sequence.RepeatCount = "0";
                        deflatedHere++;
                    }
                    fixedHere++;
                }

                // Same reasoning as undirect: see the note there. A pet with no misplayed performance already
                // meets this rung, and saying "skip" left it below the current format for ever.
                if (fixedHere == 0 &&
                    string.Equals(root.Header.Version,
                                  PetEmitter.NextFormatVersionAfter(root.Header.Version), StringComparison.Ordinal))
                { Console.WriteLine(name.PadRight(36) + " skip (no misplayed performances, already at that format)"); skipped++; continue; }

                root.Header.Version = PetEmitter.NextFormatVersionAfter(root.Header.Version);
                string commitFailure;
                if (!CommitMigratedPet(path, root, out commitFailure))
                { Console.Error.WriteLine(name.PadRight(36) + " " + commitFailure); failures++; continue; }
                petsChanged++; fixedLoops += fixedHere; unloopedTotal += unloopedHere; deflatedTotal += deflatedHere;
                Console.WriteLine(name.PadRight(36) + " fixed " + fixedHere + " performance(s): " +
                    unloopedHere + " unlooped, " + deflatedHere + " deflated");
            }

            Console.WriteLine();
            if (unresolved.Count > 0)
            {
                // Said on every run, including a clean one, because this is the half the migration cannot do.
                Console.WriteLine("DEGRADED: " + unresolved.Count + " self-looping name(s) are not in the bundled conf, so their");
                Console.WriteLine("source intent is unknown and they were LEFT AS THEY ARE. Travel names among these");
                Console.WriteLine("(climb, descend, walk_*) are correct to loop; the rest need the source skin to judge:");
                foreach (KeyValuePair<string, int> kv in unresolved)
                    Console.WriteLine("    " + kv.Key.PadRight(30) + " x" + kv.Value);
                Console.WriteLine();
            }
            Console.WriteLine("pets " + pets.Count + "   changed " + petsChanged + "   performances fixed " + fixedLoops +
                " (" + unloopedTotal + " unlooped, " + deflatedTotal + " deflated)" +
                "   unresolved names " + unresolved.Count + "   skipped " + skipped + "   failures " + failures);
            return failures == 0 ? 0 : 1;
        }

        /// <summary>
        /// Give a non-locomotion jump an eligible border edge at a screen side, the screen top and a
        /// window top. Before this, such a state's ONLY border edges were `taskbar` and
        /// `window-bottom`, so meeting any other border left nothing eligible: the host's
        /// SetNextGeneralAnimation returned -1, FormCompanion set bLeavingScreen, and the pet walked
        /// off the screen and respawned with its monitor re-rolled under multiscreen.
        ///
        /// MEASURED over all 54 shipped companions with the host's own TNextAnimation.Eligible: 87
        /// (state, situation) pairs across 14 converted pets, splitting exactly 29 / 29 / 29 over
        /// VERTICAL, HORIZONTAL and WINDOW|WINDOW_TOP. The emitter now names these three itself, but an
        /// emitter fix cannot rewrite emitted XML and the source skins are not in this repo, so the
        /// shipped pets need a migration -- which is what the ladder is for.
        ///
        /// SELECTED BY THE MEASURED SHAPE: a border with at least one edge, every edge of which
        /// declares taskbar or window-bottom. That is the non-locomotion jump signature, and selecting
        /// on it rather than on "looks like a jump" means a state that already has an answer at those
        /// borders is never touched.
        ///
        /// Routed to `fall`, matching the emitter, and for its reason: a turn flips facing and returns
        /// to the hub, which is idle behaviour for a pet still in the air, while `fall` is the
        /// descend-and-land state and already carries the window-top edge a descent needs.
        /// </summary>
        private static int Reground(string petsDirectory)
        {
            if (!Directory.Exists(petsDirectory)) { Console.Error.WriteLine("No such directory: " + petsDirectory); return 2; }

            List<string> pets = ConvertedPetDirectories(petsDirectory);
            if (pets.Count == 0) return 2;

            // The three the host raises that an ungrounded jump had no answer for. Not "none": that edge
            // is eligible at the TASKBAR as well, and adding it here would re-introduce the facing-flip
            // landing the emitter's taskbar edges were written to replace.
            string[] situations = new[] { "vertical", "horizontal", "window-top" };

            int petsChanged = 0, skipped = 0, failures = 0, statesFixed = 0, edgesAdded = 0;
            foreach (string petDir in pets)
            {
                string name = Path.GetFileName(petDir);
                string path = Path.Combine(petDir, "animations.xml");

                XmlData.RootNode root;
                string error;
                if (!ShimejiEngine.TryValidate(File.ReadAllText(path, Encoding.UTF8), out root, out error))
                { Console.WriteLine(name.PadRight(36) + " SKIP (invalid: " + error + ")"); skipped++; continue; }

                // The same two gates every other migration uses. The author gate keeps this off the
                // hand-authored pets absolutely: they have real jumps and real border sets, and 1713 of
                // the 1800 measured dead ends are theirs -- whether a hand-authored pet walking off the
                // screen is WANTED is an open question and not this migration's to answer.
                if (root.Header == null ||
                    !string.Equals(root.Header.Author, PetEmitter.ConvertedAuthor, StringComparison.Ordinal))
                { Console.WriteLine(name.PadRight(36) + " skip (not converter output)"); skipped++; continue; }
                if (!string.Equals(root.Header.Version, PetEmitter.ConvertedFormatVersionUngroundedJumps, StringComparison.Ordinal))
                { Console.WriteLine(name.PadRight(36) + SkipOrStranded(root.Header.Version)); skipped++; continue; }
                if (root.Animations == null || root.Animations.Animation == null)
                { Console.WriteLine(name.PadRight(36) + " skip (no animations)"); skipped++; continue; }

                XmlData.AnimationNode fall = null;
                foreach (XmlData.AnimationNode a in root.Animations.Animation)
                    if (a != null && string.Equals(a.Name, "fall", StringComparison.OrdinalIgnoreCase)) fall = a;
                if (fall == null)
                { Console.WriteLine(name.PadRight(36) + " skip (no fall to descend into)"); skipped++; continue; }

                int fixedHere = 0, addedHere = 0;
                foreach (XmlData.AnimationNode a in root.Animations.Animation)
                {
                    if (a == null || a.Border == null || a.Border.Next == null || a.Border.Next.Length == 0) continue;

                    // THE SHAPE. Every edge must be taskbar or window-bottom; one edge declaring anything
                    // else means the state already has an answer somewhere and is not ours to change.
                    bool onlyGroundAndCeiling = true;
                    foreach (XmlData.NextNode n in a.Border.Next)
                    {
                        if (n == null) continue;
                        string flag = n.OnlyFlag ?? "";
                        if (!string.Equals(flag, "taskbar", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(flag, "window-bottom", StringComparison.OrdinalIgnoreCase))
                        { onlyGroundAndCeiling = false; break; }
                    }
                    if (!onlyGroundAndCeiling) continue;

                    // All three, unconditionally. The shape test just proved every edge is taskbar or
                    // window-bottom, so none of the three situations can already be present: an "already has
                    // this edge" loop and an "added nothing" bail used to sit here, could never run, and their
                    // comment credited them with the idempotence that the exact version gate above provides
                    // (a second run sees 1.2 and never reaches this line; RA-369).
                    var edges = new List<XmlData.NextNode>(a.Border.Next);
                    foreach (string situation in situations)
                        edges.Add(new XmlData.NextNode { Value = fall.Id, Probability = 100, OnlyFlag = situation });
                    a.Border.Next = edges.ToArray();
                    fixedHere++;
                    addedHere += situations.Length;
                }

                root.Header.Version = PetEmitter.NextFormatVersionAfter(root.Header.Version);
                string commitFailure;
                if (!CommitMigratedPet(path, root, out commitFailure))
                { Console.Error.WriteLine(name.PadRight(36) + " " + commitFailure); failures++; continue; }
                petsChanged++; statesFixed += fixedHere; edgesAdded += addedHere;
                Console.WriteLine(name.PadRight(36) + " grounded " + fixedHere + " state(s), " + addedHere + " edge(s)");
            }
            Console.WriteLine();
            Console.WriteLine("pets " + pets.Count + "   changed " + petsChanged + "   states " + statesFixed +
                "   edges " + edgesAdded + "   skipped " + skipped + "   failures " + failures);
            return failures > 0 ? 1 : 0;
        }

        /// <summary>
        /// What to print when a migration declines a pet because of its format version.
        ///
        /// "skip (already at format 0.2)" reads as "nothing to do", and for 0.2 it means the opposite: no
        /// migration can move that pet on, because 0.3 is the version that gained the ceiling region and a
        /// region needs sprite frames only a fresh conversion can produce. A pet stranded there stays
        /// stranded however many verbs you run, and the old line never said so.
        /// </summary>
        private static string SkipOrStranded(string version)
        {
            string v = version ?? "?";
            if (PetEmitter.FormatVersionIsStranded(version))
                return " STRANDED at format " + v + " -- no migration can move this pet on; re-convert it "
                     + "from its source skin";
            string verb = PetEmitter.MigrationVerbFor(version);
            if (verb != null)
                return " skip (at format " + v + "; `" + verb + "` is the verb for it)";
            return " skip (already at format " + v + ")";
        }

        /// <summary>Whether an emitted animation's name is one the host binds as an entry point, read from the
        /// engine's one array (PetGraph.ReservedEntryPointNames through ShimejiEngine.ReservedEntryPointNames)
        /// rather than a literal of its own. This was a fourth production copy of the four names, outside F432's
        /// inventory and unread by either drift gate, so a fifth entry point added to the loader and the array
        /// would have left reclimb and restsplit retiming the new magic animation as an ordinary pose (RA-370).
        /// OrdinalIgnoreCase, as before: collision avoidance is the conservative direction, and the emitter
        /// writes these names in lowercase exactly.</summary>
        private static bool IsMagicName(string name)
        {
            foreach (string magic in ShimejiEngine.ReservedEntryPointNames)
                if (string.Equals(name, magic, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static int EndY(XmlData.AnimationNode a) { return ParseCoord(a.End != null ? a.End.Y : null); }

        private static int StartY(XmlData.AnimationNode a) { return ParseCoord(a.Start != null ? a.Start.Y : null); }
        private static int StartX(XmlData.AnimationNode a) { return ParseCoord(a.Start != null ? a.Start.X : null); }
        private static int EndX(XmlData.AnimationNode a) { return ParseCoord(a.End != null ? a.End.X : null); }

        // A coordinate may be an EXPRESSION in this format (the sheep use random*.../screenW). A converted pet
        // never has one, and returning 0 for anything unparseable is what keeps this migration off the ones
        // that do rather than mangling them.
        private static int ParseCoord(string value)
        {
            int parsed;
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : 0;
        }

        private static void SetXy(XmlData.MovingNode m, int x, int y)
        {
            if (m == null) return;
            m.X = x.ToString(CultureInfo.InvariantCulture);
            m.Y = y.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>A border's edges with every edge carrying the given only-flag removed. Used both to strip
        /// an edge a flattened animation can no longer reach, and to make re-running idempotent.</summary>
        private static XmlData.NextNode[] WithoutOnly(XmlData.HitNode border, string onlyFlag)
        {
            var kept = new List<XmlData.NextNode>();
            if (border != null && border.Next != null)
                foreach (XmlData.NextNode n in border.Next)
                    if (n != null && !string.Equals(n.OnlyFlag, onlyFlag, StringComparison.Ordinal)) kept.Add(n);
            return kept.ToArray();
        }

        // A locomotion spoke turns at the screen edge: it has a border whose next targets an animation
        // named "turn". This keeps the migration from touching a hand-authored pet that merely uses repeat="6".
        private static bool TurnsAtBorder(XmlData.AnimationNode a, Dictionary<int, string> nameById)
        {
            if (a.Border == null || a.Border.Next == null) return false;
            foreach (XmlData.NextNode n in a.Border.Next)
            {
                string target;
                if (n != null && nameById.TryGetValue(n.Value, out target) &&
                    string.Equals(target, "turn", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // One frame's on-screen interval in ms: the mean of the animation's start and end interval (a
        // locomotion animation is near-constant, so the mean is its per-frame time). Falls back to whichever
        // end is present. 0 when neither parses, which keeps LocoRepeatCount at its ceiling (a no-op here).
        private static int IntervalMs(XmlData.AnimationNode a)
        {
            int s = ParseMs(a.Start != null ? a.Start.Interval : null);
            int e = ParseMs(a.End != null ? a.End.Interval : null);
            if (s > 0 && e > 0) return (s + e) / 2;
            return s > 0 ? s : e;
        }

        private static int ParseMs(string value)
        {
            int ms;
            return int.TryParse(value, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out ms) && ms > 0 ? ms : 0;
        }
    }
}
