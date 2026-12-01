using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace DesktopAICompanion
{
    /// <summary>
    /// --catalog-selftest's checks of a catalog companion's tick variant (N-shipped-shimeji-tick-01): the parser keeps an
    /// entry whose variant it refuses, the floor decides which file set a host installs, and the install, freshness,
    /// replace and uninstall rules hold on a scratch library with a SYNTHETIC two-member pack (the security self-test's
    /// tick fixture on the bundled pet's sheet, given a pack header). Nothing here touches the user's library, the network
    /// or a skin from the catalog. Every label starts "tick variant:" so `--only=bl/c` mutation cases name them by part,
    /// except the follow-up's (design section 4.1), which start "catalog install:", beginning with the file primitives
    /// of CatalogFiles on a scratch folder of their own.
    /// </summary>
    internal static class CatalogTickVariantSelfTest
    {
        private const string PetUrlBase = "https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/Companions/";
        private const string PackId = "synthetic-pack-01";
        private const string MainKey = "Alpha One";
        private const string HelperKey = "Helper_B";

        internal static void Run(Action<string, bool> check)
        {
            try { Parsing(check); }
            catch (Exception ex) { check("tick variant: the parse checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            try { Floors(check); }
            catch (Exception ex) { check("tick variant: the floor checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            try { Library(check); }
            catch (Exception ex) { check("tick variant: the library checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            try { Files(check); }
            catch (Exception ex) { check("catalog install: the file primitive checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
        }

        // ---- the catalog parser -------------------------------------------------------------------------------------

        private static string Member(string key, string file, string sha, int bytes)
        {
            return "{ \"key\": \"" + key + "\", \"url\": \"" + PetUrlBase + "fox/tick/" + file + "\", \"sha256\": \"" + sha +
                   "\", \"bytes\": " + bytes + " }";
        }

        private static string Variant(string floor, string pack, string main, string members, string counts)
        {
            return "\"tick\": { \"minHostVersion\": \"" + floor + "\", \"pack\": \"" + pack + "\", \"main\": \"" + main + "\"" +
                   (counts ?? "") + ", \"members\": [ " + members + " ] }";
        }

        private static string Entry(string tick)
        {
            return "{ \"id\": \"fox\", \"name\": \"Fox\", \"author\": \"Michelle\", \"url\": \"" + PetUrlBase +
                   "fox/animations.xml\", \"sha256\": \"" + new string('a', 64) + "\", \"bytes\": 33556" +
                   (tick == null ? "" : ", " + tick) + " }";
        }

        private static RemoteCatalog ParseOne(string entry)
        {
            return RemoteCatalogClient.Parse("{ \"version\": 1, \"companions\": [ " + entry + " ], \"packs\": [] }");
        }

        private static void Parsing(Action<string, bool> check)
        {
            string b = new string('b', 64), c = new string('c', 64);
            string two = Member("Alpha One", "alpha-one.xml", b, 2048) + ", " + Member("Helper_B", "helper-b.xml", c, 1024);
            string good = Variant("1.13.0", PackId, "Alpha One", two, ", \"animations\": 12, \"sounds\": 3");

            RemoteCatalog offered = ParseOne(Entry(good));
            CatalogCompanion fox = offered.Pets.Count == 1 ? offered.Pets[0] : null;
            CatalogTickVariant tick = fox != null ? fox.Tick : null;
            check("tick variant: a well-formed variant is read with its entry (" + (tick == null ? "none" :
                      tick.Members.Count + " members, main " + tick.MainKey + ", floor " + tick.MinHostVersion) + ")",
                  tick != null && tick.Members.Count == 2 && tick.MainKey == "Alpha One" && tick.PackId == PackId &&
                  tick.MinHostVersion == "1.13.0" && tick.Main != null && tick.Main.Sha256 == b && tick.TotalBytes == 3072 &&
                  tick.Animations == 12 && tick.Sounds == 3 && offered.TickVariantCount == 1 &&
                  offered.Rejected.Count == 0 && offered.VariantsRefused.Count == 0 &&
                  fox.Url == PetUrlBase + "fox/animations.xml" && fox.Sha256 == new string('a', 64));

            RemoteCatalog plain = ParseOne(Entry(null));
            RemoteCatalog nulled = ParseOne(Entry("\"tick\": null"));
            check("tick variant: WITNESS an entry with no variant, or a null one, is read with none and nothing refused",
                  plain.Pets.Count == 1 && plain.Pets[0].Tick == null && plain.VariantsRefused.Count == 0 && plain.TickVariantCount == 0 &&
                  nulled.Pets.Count == 1 && nulled.Pets[0].Tick == null && nulled.VariantsRefused.Count == 0);

            // Each broken variant: refused ALONE, the entry kept with its classic file, and the refusal not counted among
            // the entries refused and not offered (a pane would say the companion is missing while it is offered).
            var cases = new[]
            {
                new[] { "a variant that is not an object", "\"tick\": \"soon\"", "tick variant is not a JSON object" },
                new[] { "a variant with no floor", Variant("", PackId, "Alpha One", two, null), "has no minHostVersion" },
                new[] { "a floor with a build suffix (1.13.0-beta)", Variant("1.13.0-beta", PackId, "Alpha One", two, null), "is not 1 to 4 dot-separated numbers" },
                new[] { "a floor of five parts", Variant("1.2.3.4.5", PackId, "Alpha One", two, null), "is not 1 to 4 dot-separated numbers" },
                new[] { "an empty pack id", Variant("1.13.0", "", "Alpha One", two, null), "pack \"\" is not 1 to 64 characters" },
                new[] { "no members list", "\"tick\": { \"minHostVersion\": \"1.13.0\", \"pack\": \"p\", \"main\": \"Alpha One\" }", "has no members list" },
                new[] { "an empty members list", Variant("1.13.0", PackId, "Alpha One", "", null), "members is missing or 0" },
                new[] { "a member key with a slash", Variant("1.13.0", PackId, "A/B", Member("A/B", "a-b.xml", b, 9), null), "key \"A/B\" is not a member key" },
                new[] { "a member listed twice", Variant("1.13.0", PackId, "Alpha One", two + ", " + Member("Helper_B", "other.xml", c, 9), null), "\"Helper_B\" is listed twice" },
                new[] { "a member with a malformed sha256", Variant("1.13.0", PackId, "Alpha One", Member("Alpha One", "alpha-one.xml", "zz", 9), null), "sha256 is not 64 hex characters" },
                new[] { "a member with no byte count", Variant("1.13.0", PackId, "Alpha One", Member("Alpha One", "alpha-one.xml", b, 0), null), "bytes is missing or 0" },
                new[] { "a member hosted under another companion's folder", Variant("1.13.0", PackId, "Alpha One",
                    Member("Alpha One", "alpha-one.xml", b, 9).Replace("fox/tick/", "wolf/tick/"), null), "url is not this repository's Companions/fox/tick/" },
                new[] { "a member that is the classic file", Variant("1.13.0", PackId, "Alpha One",
                    Member("Alpha One", "alpha-one.xml", b, 9).Replace("fox/tick/alpha-one.xml", "fox/animations.xml"), null), "url is not this repository's Companions/fox/tick/" },
                new[] { "a member file that is not a safe name", Variant("1.13.0", PackId, "Alpha One", Member("Alpha One", "-alpha.xml", b, 9), null), "url is not this repository's Companions/fox/tick/" },
                new[] { "two members in one file", Variant("1.13.0", PackId, "Alpha One",
                    Member("Alpha One", "same.xml", b, 9) + ", " + Member("Helper_B", "SAME.xml", c, 9), null), "url names a file another member uses" },
                new[] { "a main that is not a member", Variant("1.13.0", PackId, "Ghost", two, null), "main \"Ghost\" is not one of its members" },
                new[] { "a negative animation count", Variant("1.13.0", PackId, "Alpha One", two, ", \"animations\": -1"), "animations is -1" },
            };
            foreach (string[] broken in cases)
            {
                RemoteCatalog read = ParseOne(Entry(broken[1]));
                string said = read.VariantsRefused.Count == 1 ? read.VariantsRefused[0].ToString() : read.VariantsRefused.Count + " variant refusals";
                check("tick variant: " + broken[0] + " is refused alone, the entry kept with its classic file (" + said + ")",
                      read.Pets.Count == 1 && read.Pets[0].Tick == null && read.Rejected.Count == 0 &&
                      read.RefusedCount(CatalogRejection.Companion) == 0 && read.VariantsRefused.Count == 1 &&
                      read.VariantsRefused[0].Id == "fox" && said.IndexOf(broken[2], StringComparison.Ordinal) >= 0 &&
                      said.EndsWith("so the classic file is offered", StringComparison.Ordinal) &&
                      read.Pets[0].Url == PetUrlBase + "fox/animations.xml");
            }

            // An entry the parser refuses is not read for a variant at all: its refusal is the entry's.
            RemoteCatalog refusedEntry = ParseOne(Entry(good).Replace("\"name\": \"Fox\"", "\"name\": \"\""));
            check("tick variant: an entry refused for its own rule is refused once, with no variant refusal beside it",
                  refusedEntry.Pets.Count == 0 && refusedEntry.Rejected.Count == 1 && refusedEntry.VariantsRefused.Count == 0);
        }

        // ---- the floor ----------------------------------------------------------------------------------------------

        private static void Floors(Action<string, bool> check)
        {
            var variant = new CatalogTickVariant { MinHostVersion = "1.13.0", PackId = PackId, MainKey = MainKey };
            var pet = new CatalogCompanion { Id = "fox", Name = "Fox", Tick = variant };
            check("tick variant: a host below the floor, or one whose version cannot be read, installs the classic file",
                  CatalogTickInstall.Choose(pet, "1.12.0") == null && CatalogTickInstall.Choose(pet, "1.12.9.9") == null &&
                  CatalogTickInstall.Choose(pet, "") == null && CatalogTickInstall.Choose(pet, "unknown") == null);
            check("tick variant: a host at or above the floor installs the variant, a build suffix and a short form read as the module gate reads them",
                  CatalogTickInstall.Choose(pet, "1.13.0") == variant && CatalogTickInstall.Choose(pet, "1.13.0+0a1b2c3") == variant &&
                  CatalogTickInstall.Choose(pet, "1.13") == variant && CatalogTickInstall.Choose(pet, "1.14.0") == variant &&
                  CatalogTickInstall.Choose(pet, "2.0") == variant);
            check("tick variant: WITNESS an entry with no variant installs its classic file on any host",
                  CatalogTickInstall.Choose(new CatalogCompanion { Id = "fox" }, "99.0.0") == null);
        }

        // ---- the library: ids, checks, install, freshness, replace, uninstall ----------------------------------------

        private static string Doc(XmlData.RootNode classic, string member, string role, string pack)
        {
            XmlData.RootNode r = SecuritySelfTest.TickFixture(classic);
            r.Header.Features += " packs";
            r.Header.Title = member;
            r.Header.Pack = new XmlData.PackNode { Id = pack, Member = member, Role = role, Hidden = role != "main" };
            return SecuritySelfTest.Serialize(r);
        }

        private static CatalogTickVariant VariantOf(string floor, string pack, IList<KeyValuePair<string, byte[]>> members)
        {
            var variant = new CatalogTickVariant { MinHostVersion = floor, PackId = pack, MainKey = members[0].Key };
            foreach (KeyValuePair<string, byte[]> m in members)
                variant.Members.Add(new CatalogTickMember
                {
                    Key = m.Key, Url = PetUrlBase + "dp-tickpet/tick/" + CatalogTickInstall.SafeId(m.Key) + ".xml",
                    Sha256 = CompanionProvenance.HashBytes(m.Value), Bytes = m.Value.Length,
                });
            return variant;
        }

        private static Dictionary<string, byte[]> BytesOf(IList<KeyValuePair<string, byte[]>> members)
        {
            var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, byte[]> m in members) map[m.Key] = m.Value;
            return map;
        }

        private static string Hash(string root, string id)
        {
            return CompanionProvenance.HashFile(Path.Combine(root, id, "animations.xml"));
        }

        private static void Library(Action<string, bool> check)
        {
            XmlData.RootNode classic;
            string error;
            if (!CompanionXmlValidator.TryParse(Properties.Resources.animations, out classic, out error))
            {
                check("tick variant: the bundled pet parses, so the synthetic pack can be built (" + error + ")", false);
                return;
            }
            var utf8 = new UTF8Encoding(false);
            Func<string, string, string, byte[]> doc = delegate (string member, string role, string pack) { return utf8.GetBytes(Doc(classic, member, role, pack)); };
            byte[] main = doc(MainKey, "main", PackId);
            byte[] helper = doc(HelperKey, "helper", PackId);
            byte[] helper2 = utf8.GetBytes(Doc(classic, HelperKey, "helper", PackId) + "\n<!-- release 2 -->");
            byte[] edited = utf8.GetBytes(Doc(classic, HelperKey, "helper", PackId) + "\n<!-- edited -->");
            byte[] editedAgain = utf8.GetBytes(Doc(classic, HelperKey, "helper", PackId) + "\n<!-- edited again -->");
            var members = new List<KeyValuePair<string, byte[]>>
            {
                new KeyValuePair<string, byte[]>(MainKey, main), new KeyValuePair<string, byte[]>(HelperKey, helper),
            };
            XmlData.RootNode parsedMain, parsedHelper;
            string mainError, helperError;
            check("tick variant: WITNESS the synthetic members are valid tick pack documents (" + Validity(main, out parsedMain, out mainError) +
                  "; " + Validity(helper, out parsedHelper, out helperError) + ")",
                  parsedMain != null && parsedHelper != null && parsedMain.Header.Pack.Member == MainKey);

            string scratch = Path.Combine(Path.GetTempPath(), "dp-tickvariant-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            string library = Path.Combine(scratch, "library");
            string bundled = Path.Combine(scratch, "bundled");
            try
            {
                Directory.CreateDirectory(library);
                Directory.CreateDirectory(bundled);
                CatalogTickVariant variant = VariantOf("1.13.0", PackId, members);
                var pet = new CatalogCompanion { Id = "dp-tickpet", Name = "Tick pet", Url = PetUrlBase + "dp-tickpet/animations.xml",
                    Sha256 = new string('d', 64), Bytes = 9, Tick = variant };
                Dictionary<string, byte[]> bytes = BytesOf(members);
                Func<CatalogTickVariant, TickInstallPlan> plan = delegate (CatalogTickVariant v) { return CatalogTickInstall.PlanVariant(pet, v, library, bundled); };
                Func<TickInstallPlan, Dictionary<string, byte[]>, Action<string>, TickInstallOutcome> run = delegate (TickInstallPlan p, Dictionary<string, byte[]> b, Action<string> fault)
                { return CatalogTickInstall.Install(p, b, TickConsent.None, library, null, fault); };
                Action clear = delegate { foreach (string d in Directory.GetDirectories(library)) Directory.Delete(d, true); };
                // Every leg below starts from a known library (clear, or a fresh complete install), so a leg's failure
                // cannot reach the next one and a mutation names only the legs it breaks.
                Action reset = delegate { clear(); run(plan(variant), bytes, null); };
                Action<string, byte[]> place = delegate (string id, byte[] data)
                {
                    Directory.CreateDirectory(Path.Combine(library, id));
                    File.WriteAllBytes(Path.Combine(library, id, "animations.xml"), data);
                };
                string helperDir = Path.Combine(library, "dp-tickpet-helper-b");
                string helperFile = Path.Combine(helperDir, "animations.xml");
                string recordFile = Path.Combine(library, "dp-tickpet", CatalogTickInstall.RecordFileName);
                var mainOnly = new List<KeyValuePair<string, byte[]>> { new KeyValuePair<string, byte[]>(MainKey, main) };
                CatalogTickVariant dropped = VariantOf("1.13.0", PackId, mainOnly);
                var release2 = new List<KeyValuePair<string, byte[]>>
                { new KeyValuePair<string, byte[]>(MainKey, main), new KeyValuePair<string, byte[]>(HelperKey, helper2) };
                CatalogTickVariant second = VariantOf("1.13.0", PackId, release2);

                // Ids: the main member is the catalog id; another member gets Studio's slug, unique against every folder
                // in the library and the bundled companions.
                TickInstallPlan fresh = plan(variant);
                Directory.CreateDirectory(Path.Combine(bundled, "dp-tickpet-helper-b"));
                TickInstallPlan shadowed = plan(variant);
                Directory.Delete(Path.Combine(bundled, "dp-tickpet-helper-b"), true);
                check("tick variant: the main member takes the catalog id and another member Studio's slug, unique against bundled ids (" +
                      fresh.IdOf(HelperKey) + "; " + shadowed.IdOf(HelperKey) + ")",
                      fresh.IdOf(MainKey) == "dp-tickpet" && fresh.IdOf(HelperKey) == "dp-tickpet-helper-b" &&
                      shadowed.IdOf(HelperKey) == "dp-tickpet-helper-b-2" && fresh.Conflicts.Count == 0 && fresh.ConsentItems.Count == 0);

                // Checks on the downloaded bytes, before anything is written.
                check("tick variant: WITNESS the synthetic pack passes the member checks (" +
                      (CatalogTickInstall.CheckMembers(variant, bytes) ?? "accepted") + ")",
                      CatalogTickInstall.CheckMembers(variant, bytes) == null);
                var swapped = new Dictionary<string, byte[]>(bytes);
                swapped[HelperKey] = doc("Helper_C", "helper", PackId);
                string swappedSaid = CatalogTickInstall.CheckMembers(variant, swapped);
                check("tick variant: a file listed under another member's key is refused (" + swappedSaid + ")",
                      swappedSaid != null && swappedSaid.IndexOf("is member 'Helper_C'", StringComparison.Ordinal) >= 0);
                var foreignPack = new Dictionary<string, byte[]>(bytes);
                foreignPack[HelperKey] = doc(HelperKey, "helper", "another-pack");
                string foreignSaid = CatalogTickInstall.CheckMembers(variant, foreignPack);
                check("tick variant: a member of another pack is refused (" + foreignSaid + ")",
                      foreignSaid != null && foreignSaid.IndexOf("is in pack 'another-pack'", StringComparison.Ordinal) >= 0);
                var demoted = new Dictionary<string, byte[]>(bytes);
                demoted[MainKey] = doc(MainKey, "form", PackId);
                string demotedSaid = CatalogTickInstall.CheckMembers(variant, demoted);
                check("tick variant: a main member whose header is not the pack's main is refused (" + demotedSaid + ")",
                      demotedSaid != null && demotedSaid.IndexOf("its header says role 'form'", StringComparison.Ordinal) >= 0);
                var broken = new Dictionary<string, byte[]>(bytes);
                broken[HelperKey] = utf8.GetBytes("<animations><header></header></animations>");
                var missing = new Dictionary<string, byte[]>(bytes);
                missing.Remove(HelperKey);
                string brokenSaid = CatalogTickInstall.CheckMembers(variant, broken);
                string missingSaid = CatalogTickInstall.CheckMembers(variant, missing);
                check("tick variant: an invalid or missing member is refused (" + brokenSaid + "; " + missingSaid + ")",
                      brokenSaid != null && brokenSaid.StartsWith("member 'Helper_B' failed validation", StringComparison.Ordinal) &&
                      missingSaid == "member 'Helper_B' was not downloaded");

                // A classic install first: what someone who already has the companion holds (its stamp is the catalog's proof).
                byte[] classicBytes = utf8.GetBytes(Properties.Resources.animations);
                string classicDir = Path.Combine(library, "dp-tickpet");
                place("dp-tickpet", classicBytes);
                CompanionProvenance.WriteStamp(classicDir, CompanionProvenance.HashBytes(classicBytes));
                pet.Sha256 = CompanionProvenance.HashBytes(classicBytes);
                var catalog = new RemoteCatalog();
                catalog.Pets.Add(pet);
                Dictionary<string, CompanionFreshness> belowFloor = CompanionProvenance.StaleInstalled(catalog, "1.12.0", library);
                Dictionary<string, CompanionFreshness> atFloor = CompanionProvenance.StaleInstalled(catalog, "1.13.0", library);
                check("tick variant: a classic install is an update on a host that reads the variant, and current on one below its floor (" +
                      State(atFloor) + "; " + State(belowFloor) + ")",
                      atFloor.Count == 1 && atFloor["dp-tickpet"] == CompanionFreshness.UpdateAvailable && belowFloor.Count == 0);

                // The install over it: record opened first, the other member, the main member last, then the commit.
                TickInstallPlan over = plan(variant);
                TickInstallOutcome first = run(over, bytes, null);
                CatalogRecordRead record = CatalogTickInstall.ReadRecord("dp-tickpet", library);
                check("tick variant: the other members are written first and the main member last (" +
                      string.Join(", ", first.Written.ToArray()) + (first.Error != null ? "; " + first.Error : "") + (first.Refusal != null ? "; " + first.Refusal : "") + ")",
                      over.ConsentItems.Count == 0 && first.Complete && first.Written.Count == 2 &&
                      first.Written[0] == "dp-tickpet-helper-b" && first.Written[1] == "dp-tickpet");
                check("tick variant: each member is written byte for byte with its stamp, and the record holds what was written",
                      Hash(library, "dp-tickpet") == variant.Members[0].Sha256 && Hash(library, "dp-tickpet-helper-b") == variant.Members[1].Sha256 &&
                      CompanionProvenance.ReadStamp(helperDir) == variant.Members[1].Sha256 &&
                      record.Status == CatalogRecordStatus.Valid && record.Record.Pending == null && record.Record.Pack == PackId &&
                      record.Record.Members.Count == 2 && record.Record.Members[1].Id == "dp-tickpet-helper-b" &&
                      record.Record.Members[1].Sha256 == variant.Members[1].Sha256);
                CompanionPackIndex index = CompanionCatalog.PackIndexFrom(library, bundled);
                check("tick variant: the host's pack index resolves every member to the ids this install wrote",
                      index.Find(PackId, MainKey) != null && index.Find(PackId, MainKey).TypeId == "dp-tickpet" &&
                      index.Find(PackId, HelperKey) != null && index.Find(PackId, HelperKey).TypeId == "dp-tickpet-helper-b");
                Dictionary<string, CompanionFreshness> current = CompanionProvenance.StaleInstalled(catalog, "1.13.0", library);
                Dictionary<string, CompanionFreshness> downgraded = CompanionProvenance.StaleInstalled(catalog, "1.12.0", library);
                check("tick variant: an installed variant is current at its floor, and an update back to the classic file below it (" +
                      State(current) + "; " + State(downgraded) + ")",
                      current.Count == 0 && downgraded.Count == 1 && downgraded["dp-tickpet"] == CompanionFreshness.UpdateAvailable);

                // Each member counts toward the entry's freshness, the worst state winning.
                reset();
                CompanionFreshness movedOn = CatalogTickInstall.Freshness(plan(second), library);
                File.WriteAllBytes(helperFile, edited);
                CompanionFreshness changed = CatalogTickInstall.Freshness(plan(variant), library);
                File.Delete(helperFile);
                CompanionFreshness gone = CatalogTickInstall.Freshness(plan(variant), library);
                check("tick variant: a pack member the catalog moved on, edited or missing makes the entry stale (" +
                      movedOn + ", " + changed + ", " + gone + ")",
                      movedOn == CompanionFreshness.UpdateAvailable && changed == CompanionFreshness.LocallyModified &&
                      gone == CompanionFreshness.UpdateAvailable);

                // The same release again over a complete install: every member kept under its id, nothing removed.
                reset();
                TickInstallOutcome again = run(plan(variant), bytes, null);
                check("tick variant: the same release over a complete install keeps every member and removes none (" +
                      "written " + again.Written.Count + "; removed " + again.Removed.Count + ")",
                      again.Complete && again.Written.Count == 0 && again.Removed.Count == 0 && File.Exists(helperFile) &&
                      CatalogTickInstall.Freshness(plan(variant), library) == CompanionFreshness.UpToDate);

                // A release that only drops a member: an update, and it empties the member's folder of the catalog's files.
                reset();
                CompanionFreshness leftOver = CatalogTickInstall.Freshness(plan(dropped), library);
                TickInstallOutcome pruned = run(plan(dropped), BytesOf(mainOnly), null);
                check("tick variant: a release that drops a member is an update, and it removes the member this entry installed (" +
                      leftOver + "; removed " + string.Join(", ", pruned.Removed.ToArray()) + ")",
                      leftOver == CompanionFreshness.UpdateAvailable && pruned.Complete && pruned.Removed.Count == 1 &&
                      !Directory.Exists(helperDir) && CatalogTickInstall.Freshness(plan(dropped), library) == CompanionFreshness.UpToDate);

                // ...removing only the catalog's own files: a sidecar the user put in that folder stays, and so does the folder.
                reset();
                File.WriteAllText(Path.Combine(helperDir, "notes.txt"), "mine");
                TickInstallOutcome sidecar = run(plan(dropped), BytesOf(mainOnly), null);
                check("tick variant: removing a dropped member deletes only the catalog's files, so a sidecar and its folder stay (" +
                      string.Join(", ", Directory.Exists(helperDir) ? Directory.GetFiles(helperDir) : new string[0]) + ")",
                      sidecar.Complete && !File.Exists(helperFile) && !File.Exists(Path.Combine(helperDir, "catalog.sha256")) &&
                      File.Exists(Path.Combine(helperDir, "notes.txt")) && Directory.Exists(helperDir));

                // A dropped EDITED member, through the question flow the pane's update uses: the question names it and what
                // was seen in it; no keeps it and changes nothing; yes removes exactly that observation.
                reset();
                File.WriteAllBytes(helperFile, edited);
                var asked = new List<string>();
                TickInstallPlan droppedEdited = plan(dropped);
                var declined = new TickInstallOutcome();
                TickConsent no = CatalogTickInstall.Decide(ref droppedEdited, delegate { return plan(dropped); }, library, "Tick pet",
                    delegate (string q) { asked.Add(q); return false; }, declined);
                check("tick variant: a dropped edited member is named in the update's question, and no keeps it and changes nothing (" +
                      (asked.Count == 1 ? asked[0].Replace("\n", " ") : asked.Count + " questions") + ")",
                      no == null && declined.Refusal != null && asked.Count == 1 &&
                      asked[0].IndexOf("dp-tickpet-helper-b\\animations.xml: remove (sha256 " + CompanionProvenance.HashBytes(edited).Substring(0, 12), StringComparison.Ordinal) >= 0 &&
                      CompanionProvenance.HashFile(helperFile) == CompanionProvenance.HashBytes(edited) &&
                      CatalogTickInstall.Freshness(droppedEdited, library) == CompanionFreshness.LocallyModified);
                TickInstallPlan droppedYes = plan(dropped);
                TickConsent yes = CatalogTickInstall.Decide(ref droppedYes, delegate { return plan(dropped); }, library, "Tick pet",
                    delegate (string q) { return true; }, new TickInstallOutcome());
                TickInstallOutcome agreed = CatalogTickInstall.Install(droppedYes, BytesOf(mainOnly), yes, library, null, null);
                check("tick variant: WITNESS with the user's yes to that observation the edited member is removed",
                      yes != null && yes.Count == 1 && agreed.Complete && !File.Exists(helperFile));
                // A yes covers the observation it was given for, not the folder: the same file with other bytes needs a new one.
                reset();
                File.WriteAllBytes(helperFile, edited);
                TickInstallPlan seenOnce = plan(dropped);
                TickConsent once = CatalogTickInstall.Decide(ref seenOnce, delegate { return plan(dropped); }, library, "Tick pet",
                    delegate (string q) { return true; }, new TickInstallOutcome());
                File.WriteAllBytes(helperFile, editedAgain);
                TickInstallOutcome reused = CatalogTickInstall.Install(plan(dropped), BytesOf(mainOnly), once, library, null, null);
                check("tick variant: a yes covers the bytes it was given for, so a later plan over other bytes is refused (" +
                      (reused.Refusal ?? "no refusal") + ")",
                      once != null && reused.Refusal != null && reused.Refusal.IndexOf("not agreed to", StringComparison.Ordinal) >= 0 &&
                      CompanionProvenance.HashFile(helperFile) == CompanionProvenance.HashBytes(editedAgain));

                // An edit BETWEEN the question and the write: the file is observed again right before it is replaced, and the
                // change stops the update with the record open; the user's newest bytes survive.
                reset();
                File.WriteAllBytes(helperFile, edited);
                TickInstallPlan racing = plan(second);
                TickConsent raced = CatalogTickInstall.Decide(ref racing, delegate { return plan(second); }, library, "Tick pet",
                    delegate (string q) { File.WriteAllBytes(helperFile, editedAgain); return true; }, new TickInstallOutcome());
                TickInstallOutcome stopped = CatalogTickInstall.Install(racing, BytesOf(release2), raced, library, null, null);
                check("tick variant: an edit between the question and the write stops the update and keeps the newest bytes (" +
                      (stopped.Error ?? stopped.Refusal ?? "no stop") + ")",
                      raced != null && !stopped.Complete && stopped.Error != null && stopped.Error.IndexOf("changed since the plan was made", StringComparison.Ordinal) >= 0 &&
                      CompanionProvenance.HashFile(helperFile) == CompanionProvenance.HashBytes(editedAgain) &&
                      CatalogTickInstall.HasPending("dp-tickpet", library));

                // A DAMAGED record: a repair state, never "no record"; nothing runs; the user may set it aside, and what the
                // catalog can then no longer prove it wrote is named before it is touched.
                reset();
                File.WriteAllText(recordFile, "{ not json");
                TickInstallPlan damaged = plan(variant);
                TickInstallOutcome refusedDamaged = run(damaged, bytes, null);
                string mainBefore = Hash(library, "dp-tickpet"), helperBefore = Hash(library, "dp-tickpet-helper-b");
                var repairAsked = new List<string>();
                TickInstallPlan repairing = plan(variant);
                TickConsent repaired = CatalogTickInstall.Decide(ref repairing, delegate { return plan(variant); }, library, "Tick pet",
                    delegate (string q) { repairAsked.Add(q); return true; }, new TickInstallOutcome());
                check("tick variant: a damaged record is a repair state that changes nothing until it is set aside, then names what it can no longer prove (" +
                      CatalogTickInstall.Freshness(damaged, library) + "; " + (refusedDamaged.Refusal ?? "no refusal") + "; " + repairAsked.Count + " questions)",
                      damaged.RecordProblem != null && CatalogTickInstall.Freshness(damaged, library) == CompanionFreshness.RecordDamaged &&
                      refusedDamaged.Refusal != null && refusedDamaged.Written.Count == 0 &&
                      Hash(library, "dp-tickpet") == mainBefore && Hash(library, "dp-tickpet-helper-b") == helperBefore &&
                      repairAsked.Count == 2 && repairAsked[0].IndexOf("is damaged", StringComparison.Ordinal) >= 0 &&
                      repairAsked[1].IndexOf("dp-tickpet-helper-b: remove another copy of this pack", StringComparison.Ordinal) >= 0 &&
                      File.Exists(recordFile + ".damaged") && repaired != null);

                // A hash MISSING from a row is a damaged record too, for an update and for an uninstall alike.
                reset();
                JsonObject rowed = (JsonObject)JsonNode.Parse(File.ReadAllText(recordFile));
                ((JsonObject)((JsonArray)rowed["members"])[1]).Remove("sha256");
                File.WriteAllText(recordFile, rowed.ToJsonString());
                CatalogRecordRead missingHash = CatalogTickInstall.ReadRecord("dp-tickpet", library);
                TickInstallPlan missingUninstall = CatalogTickInstall.PlanUninstall("dp-tickpet", library, false);
                check("tick variant: a row without its hash makes the record damaged, for an update and an uninstall (" + missingHash.Reason + ")",
                      missingHash.Status == CatalogRecordStatus.Invalid && missingHash.Reason.IndexOf("sha256", StringComparison.Ordinal) >= 0 &&
                      plan(variant).RecordProblem != null && missingUninstall.RecordProblem != null && missingUninstall.Removals.Count == 0 &&
                      CatalogTickInstall.RemovePartners(missingUninstall, TickConsent.To(missingUninstall), library, null, null).Refusal != null);

                // A record that names another entry is damaged too: it is not this entry's proof.
                reset();
                JsonObject named = (JsonObject)JsonNode.Parse(File.ReadAllText(recordFile));
                named["entry"] = "someone-else";
                File.WriteAllText(recordFile, named.ToJsonString());
                CatalogRecordRead otherEntry = CatalogTickInstall.ReadRecord("dp-tickpet", library);
                check("tick variant: a record naming another entry is damaged (" + otherEntry.Reason + ")",
                      otherEntry.Status == CatalogRecordStatus.Invalid && otherEntry.Reason.IndexOf("someone-else", StringComparison.Ordinal) >= 0);

                // A member edited AFTER the plan was made, with nothing asked (it was the catalog's then): the removal observes
                // it again, keeps it, and leaves the operation open.
                reset();
                TickInstallPlan stale = plan(dropped);
                File.WriteAllBytes(helperFile, edited);
                TickInstallOutcome late = run(stale, BytesOf(mainOnly), null);
                check("tick variant: a member edited after the plan was made is kept by the removal and the operation stays open (" +
                      (late.Error ?? "no error") + ")",
                      stale.ConsentItems.Count == 0 && !late.Complete && late.Error != null &&
                      CompanionProvenance.HashFile(helperFile) == CompanionProvenance.HashBytes(edited) &&
                      CatalogTickInstall.HasPending("dp-tickpet", library));

                // A new download beside the same pack imported by Companion Studio, one copy sorting before the catalog id
                // and one after, the latter edited: refused and left byte for byte without a yes; with one, exactly the files
                // shown go and the index resolves to this install.
                clear();
                place("aa-studio-main", main);
                place("zz-studio-helper", edited);
                File.WriteAllText(Path.Combine(library, "zz-studio-helper", "studio-notes.txt"), "studio");
                TickInstallPlan beside = plan(variant);
                TickInstallOutcome refusedBeside = run(beside, bytes, null);
                var studioAsked = new List<string>();
                TickInstallPlan besideNo = plan(variant);
                TickConsent studioNo = CatalogTickInstall.Decide(ref besideNo, delegate { return plan(variant); }, library, "Tick pet",
                    delegate (string q) { studioAsked.Add(q); return false; }, new TickInstallOutcome());
                check("tick variant: a new download beside a Companion Studio install of the pack is refused and touches nothing (" +
                      string.Join(", ", beside.Conflicts.ConvertAll(c => c.Id).ToArray()) + "; " + (refusedBeside.Refusal ?? "no refusal") + ")",
                      beside.Conflicts.Count == 2 && refusedBeside.Refusal != null && studioNo == null && studioAsked.Count == 1 &&
                      studioAsked[0].IndexOf("zz-studio-helper: remove another copy of this pack, 2 file(s)", StringComparison.Ordinal) >= 0 &&
                      !Directory.Exists(Path.Combine(library, "dp-tickpet")) &&
                      Hash(library, "aa-studio-main") == CompanionProvenance.HashBytes(main) &&
                      Hash(library, "zz-studio-helper") == CompanionProvenance.HashBytes(edited));
                TickInstallPlan besideYes = plan(variant);
                TickConsent studioYes = CatalogTickInstall.Decide(ref besideYes, delegate { return plan(variant); }, library, "Tick pet",
                    delegate (string q) { return true; }, new TickInstallOutcome());
                TickInstallOutcome migrated = CatalogTickInstall.Install(besideYes, bytes, studioYes, library, null, null);
                CompanionPackIndex after = CompanionCatalog.PackIndexFrom(library, bundled);
                check("tick variant: WITNESS with the user's yes the files shown are removed and the index resolves to this install",
                      migrated.Complete && !Directory.Exists(Path.Combine(library, "aa-studio-main")) &&
                      !Directory.Exists(Path.Combine(library, "zz-studio-helper")) &&
                      after.Find(PackId, MainKey).TypeId == "dp-tickpet" && after.Find(PackId, HelperKey).TypeId == "dp-tickpet-helper-b");

                // An unrelated duplicate of a member beside an installed entry: the update refuses and keeps it.
                reset();
                place("copy-of-helper", helper);
                TickInstallPlan duplicate = plan(variant);
                TickInstallOutcome refusedDuplicate = run(duplicate, bytes, null);
                check("tick variant: an update beside an unrelated duplicate of a member is refused, keeps it, and reads as shadowed (" +
                      string.Join(", ", duplicate.Conflicts.ConvertAll(c => c.Id).ToArray()) + "; " + CatalogTickInstall.Freshness(duplicate, library) + ")",
                      duplicate.Conflicts.Count == 1 && duplicate.Conflicts[0].Id == "copy-of-helper" && refusedDuplicate.Refusal != null &&
                      File.Exists(Path.Combine(library, "copy-of-helper", "animations.xml")) &&
                      CatalogTickInstall.Freshness(duplicate, library) == CompanionFreshness.Shadowed);

                // Bytes alone adopt nothing: the catalog's exact main file in the catalog id's folder, written by someone else
                // (no record, no stamp), is still a file the catalog cannot prove it wrote.
                clear();
                place("dp-tickpet", main);
                TickInstallPlan identical = plan(variant);
                check("tick variant: identical bytes the catalog did not write are not adopted (" + identical.ConsentItems.Count + " to agree to)",
                      identical.ConsentItems.Count == 1 && identical.ConsentItems[0].Id == "dp-tickpet" &&
                      run(identical, bytes, null).Refusal != null);

                // An unreadable file stops the plan with its reason, and the entry reads as unreadable.
                reset();
                using (new FileStream(helperFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    TickInstallPlan locked = plan(dropped);
                    TickInstallOutcome lockedOut = run(locked, BytesOf(mainOnly), null);
                    check("tick variant: an unreadable file stops the plan with its reason (" + (lockedOut.Refusal ?? "no refusal") + ")",
                          locked.Blocked.Count == 1 && lockedOut.Refusal != null && lockedOut.Refusal.IndexOf("could not be read", StringComparison.Ordinal) >= 0 &&
                          CatalogTickInstall.Freshness(locked, library) == CompanionFreshness.Unreadable);
                }

                // A failure on the LAST write (the main member): the record stays open, the entry reads as incomplete, and a
                // retry writes the same ids and finishes.
                clear();
                TickInstallOutcome failedMain = run(plan(variant), bytes, delegate (string step) { if (step == "write:dp-tickpet") throw new IOException("injected failure"); });
                CompanionFreshness afterFailure = CatalogTickInstall.Freshness(plan(variant), library);
                TickInstallOutcome retried = run(plan(variant), bytes, null);
                check("tick variant: a failure on the last write leaves the install open, and a retry writes the same ids and finishes (" +
                      afterFailure + "; " + string.Join(", ", retried.Written.ToArray()) + ")",
                      !failedMain.Complete && afterFailure == CompanionFreshness.Incomplete && retried.Complete &&
                      retried.Written.Count == 1 && retried.Written[0] == "dp-tickpet" &&
                      !Directory.Exists(Path.Combine(library, "dp-tickpet-helper-b-2")) && !CatalogTickInstall.HasPending("dp-tickpet", library) &&
                      CatalogTickInstall.Freshness(plan(variant), library) == CompanionFreshness.UpToDate);

                // The first install interrupted, then CANCELLED locally, with no catalog: the files its record proves it wrote
                // go, then the record and the folder.
                clear();
                run(plan(variant), bytes, delegate (string step) { if (step == "write:dp-tickpet") throw new IOException("injected failure"); });
                List<string> unfinished = CatalogTickInstall.UnfinishedInstalls(library);
                TickInstallPlan cancel = CatalogTickInstall.PlanUninstall("dp-tickpet", library, true);
                TickInstallOutcome cancelled = CatalogTickInstall.RemovePartners(cancel, TickConsent.None, library, null, null);
                check("tick variant: an interrupted first install is listed locally and cancelled without the catalog (" +
                      string.Join(", ", unfinished.ToArray()) + "; removed " + string.Join(", ", cancelled.Removed.ToArray()) + ")",
                      unfinished.Count == 1 && unfinished[0] == "dp-tickpet" && cancelled.Complete && cancelled.Removed.Count == 1 &&
                      !Directory.Exists(helperDir) && !Directory.Exists(Path.Combine(library, "dp-tickpet")) &&
                      CatalogTickInstall.UnfinishedInstalls(library).Count == 0);

                // An update interrupted after it rewrote a member (at its commit), then UNINSTALLED: the update's own bytes are
                // the catalog's, so nothing is asked and the member goes.
                reset();
                TickInstallOutcome interrupted = run(plan(second), BytesOf(release2), delegate (string step) { if (step == "commit") throw new IOException("injected failure"); });
                bool interruptedAfterWrite = !interrupted.Complete && Hash(library, "dp-tickpet-helper-b") == CompanionProvenance.HashBytes(helper2);
                TickInstallPlan switched = CatalogTickInstall.PlanUninstall("dp-tickpet", library, false);
                TickInstallOutcome switchedOut = CatalogTickInstall.RemovePartners(switched, TickConsent.None, library, null, null);
                check("tick variant: an interrupted update then an uninstall removes the update's own member without asking (" +
                      switched.ConsentItems.Count + " to agree to; removed " + string.Join(", ", switchedOut.Removed.ToArray()) + ")",
                      interruptedAfterWrite && switched.ConsentItems.Count == 0 && switchedOut.Complete &&
                      switchedOut.Removed.Count == 1 && !File.Exists(helperFile));

                // Two interrupted updates in a row: the second must still know the first one's writes, so the third attempt
                // asks nothing about the catalog's own bytes.
                reset();
                var release3 = new List<KeyValuePair<string, byte[]>>
                { new KeyValuePair<string, byte[]>(MainKey, main), new KeyValuePair<string, byte[]>(HelperKey, editedAgain) };
                CatalogTickVariant third = VariantOf("1.13.0", PackId, release3);
                TickInstallOutcome firstStop = run(plan(second), BytesOf(release2), delegate (string step) { if (step == "commit") throw new IOException("injected failure"); });
                TickInstallOutcome secondStop = run(plan(third), BytesOf(release3), delegate (string step) { if (step == "write:dp-tickpet-helper-b") throw new IOException("injected failure"); });
                TickInstallPlan thirdTry = plan(third);
                TickInstallOutcome thirdOut = run(thirdTry, BytesOf(release3), null);
                check("tick variant: an operation opened over an interrupted one keeps every hash the catalog wrote (" +
                      thirdTry.ConsentItems.Count + " to agree to; " + (thirdOut.Refusal ?? thirdOut.Error ?? "finished") + ")",
                      !firstStop.Complete && !secondStop.Complete && thirdTry.ConsentItems.Count == 0 && thirdOut.Complete &&
                      Hash(library, "dp-tickpet-helper-b") == CompanionProvenance.HashBytes(editedAgain));

                // A failure on CLEANUP after a renamed pack's new main is written: the old member stays named in the open
                // record, so the retry removes it, although the main member's header no longer names the old pack.
                reset();
                var renamedMembers = new List<KeyValuePair<string, byte[]>>
                {
                    new KeyValuePair<string, byte[]>(MainKey, doc(MainKey, "main", "synthetic-pack-02")),
                    new KeyValuePair<string, byte[]>("Helper_C", doc("Helper_C", "helper", "synthetic-pack-02")),
                };
                CatalogTickVariant renamed = VariantOf("1.13.0", "synthetic-pack-02", renamedMembers);
                TickInstallOutcome failedCleanup = run(plan(renamed), BytesOf(renamedMembers),
                    delegate (string step) { if (step == "remove:dp-tickpet-helper-b") throw new IOException("injected failure"); });
                CompanionFreshness openCleanup = CatalogTickInstall.Freshness(plan(renamed), library);
                TickInstallOutcome finished = run(plan(renamed), BytesOf(renamedMembers), null);
                check("tick variant: a failure on cleanup keeps the old member in the open record, and the retry removes it (" +
                      openCleanup + "; removed " + string.Join(", ", finished.Removed.ToArray()) + ")",
                      !failedCleanup.Complete && openCleanup == CompanionFreshness.Incomplete && finished.Complete &&
                      finished.Removed.Count == 1 && finished.Removed[0] == "dp-tickpet-helper-b" && !Directory.Exists(helperDir) &&
                      File.Exists(Path.Combine(library, "dp-tickpet-helper-c", "animations.xml")) &&
                      CatalogTickInstall.Freshness(plan(renamed), library) == CompanionFreshness.UpToDate);

                // Uninstall: only what the record names, the members first; a failure part way leaves the main member and its
                // record, and the next attempt finishes. A same-pack folder the entry did not install is never named.
                reset();
                place("aa-foreign-copy", doc("Spare", "helper", PackId));
                TickInstallPlan uninstall = CatalogTickInstall.PlanUninstall("dp-tickpet", library, false);
                TickInstallOutcome halfway = CatalogTickInstall.RemovePartners(uninstall, TickConsent.None, library, null,
                    delegate (string step) { if (step == "remove:dp-tickpet-helper-b") throw new IOException("injected failure"); });
                bool afterHalfway = File.Exists(Path.Combine(library, "dp-tickpet", "animations.xml")) && File.Exists(helperFile) &&
                    CatalogTickInstall.PlanUninstall("dp-tickpet", library, false).Removals.Count == 1;
                TickInstallOutcome rest = CatalogTickInstall.RemovePartners(CatalogTickInstall.PlanUninstall("dp-tickpet", library, false), TickConsent.None, library, null, null);
                check("tick variant: an uninstall removes only the members the record names, and one that fails part way is finished by the next (" +
                      string.Join(", ", uninstall.Removals.ConvertAll(f => f.Id).ToArray()) + "; removed " + string.Join(", ", rest.Removed.ToArray()) + ")",
                      uninstall.Removals.Count == 1 && uninstall.Removals[0].Id == "dp-tickpet-helper-b" && !halfway.Complete && afterHalfway &&
                      rest.Complete && rest.Removed.Count == 1 && !File.Exists(helperFile) &&
                      File.Exists(Path.Combine(library, "aa-foreign-copy", "animations.xml")) && !File.Exists(recordFile));

                // Back to the classic file: the main file observed again before it is replaced; the record's other members go
                // after the write, and the record with them.
                reset();
                TickInstallPlan toClassic = CatalogTickInstall.PlanClassic(pet, library, bundled);
                var back = new TickInstallOutcome();
                CatalogTickInstall.Open(toClassic, library);
                string classicChange = CatalogTickInstall.Unchanged(toClassic.Writes[0], library);
                File.WriteAllBytes(Path.Combine(classicDir, "animations.xml"), classicBytes);
                CatalogTickInstall.Finish(toClassic, TickConsent.None, library, null, null, back);
                check("tick variant: going back to the classic file removes the members the record names, and the record (" +
                      string.Join(", ", back.Removed.ToArray()) + ")",
                      classicChange == null && back.Complete && back.Removed.Count == 1 && back.Removed[0] == "dp-tickpet-helper-b" &&
                      !File.Exists(helperFile) && !File.Exists(recordFile) && File.Exists(Path.Combine(classicDir, "animations.xml")));
            }
            finally
            {
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch (Exception) { }
                check("tick variant: the scratch library was removed", !Directory.Exists(scratch));
            }
        }

        // ---- the file primitives (CatalogFiles; design 1.3, amendments A2, A3 and A7) ---------------------------------

        private static string Sha(string path)
        {
            return CompanionProvenance.HashFile(path);
        }

        /// <summary>The names directly in <paramref name="folder"/>, sorted, so a leg can say nothing else was left there.</summary>
        private static string Names(string folder)
        {
            var names = new List<string>();
            foreach (string entry in Directory.EnumerateFileSystemEntries(folder)) names.Add(Path.GetFileName(entry));
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return string.Join(", ", names.ToArray());
        }

        /// <summary>A junction at <paramref name="link"/> to <paramref name="target"/>, by mklink /J (.NET has no junction
        /// API; cmd.exe by its full path, as ShimejiWindowSelfTest's copy).</summary>
        private static bool MakeJunction(string link, string target)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    "/c mklink /J \"" + link + "\" \"" + target + "\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                };
                using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi))
                    p.WaitForExit(5000);
                return Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void Files(Action<string, bool> check)
        {
            var utf8 = new UTF8Encoding(false);
            string scratch = Path.Combine(Path.GetTempPath(), "dp-catalogfiles-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            string library = Path.Combine(scratch, "library");
            string outside = Path.Combine(scratch, "outside");
            string folder = Path.Combine(library, "fox");
            string file = Path.Combine(folder, "animations.xml");
            var links = new List<string>();
            try
            {
                Directory.CreateDirectory(folder);
                Directory.CreateDirectory(outside);
                byte[] a = utf8.GetBytes("<a/>"), b = utf8.GetBytes("<b/>"), c = utf8.GetBytes("<c/>");
                string shaA = CompanionProvenance.HashBytes(a), shaB = CompanionProvenance.HashBytes(b), shaC = CompanionProvenance.HashBytes(c);
                Action<byte[]> put = delegate (byte[] bytes) { File.WriteAllBytes(file, bytes); };
                // Every leg below starts from a folder holding only what it puts there, so a mutant's leftovers (a kept
                // copy, a backup) cannot reach the next leg and a mutation names only the leg it breaks.
                Action clean = delegate { foreach (string leftover in Directory.GetFiles(folder)) File.Delete(leftover); };

                // Observe: by opening, never by asking whether the path exists.
                put(a);
                CatalogFileObservation hashed = CatalogFiles.Observe(file);
                CatalogFileObservation absent = CatalogFiles.Observe(Path.Combine(folder, "missing.xml"));
                CatalogFileObservation noFolder = CatalogFiles.Observe(Path.Combine(library, "nobody", "animations.xml"));
                check("catalog install: Observe reads a file as its sha256, and a missing file or folder as absent (" + hashed + "; " + absent + "; " + noFolder + ")",
                      hashed.State == CatalogFileState.Hashed && hashed.Hash == shaA &&
                      absent.State == CatalogFileState.Absent && noFolder.State == CatalogFileState.Absent);
                string recordFolder = Path.Combine(folder, "catalog.install.json");
                Directory.CreateDirectory(recordFolder);
                CatalogFileObservation folderSeen = CatalogFiles.Observe(recordFolder);
                Directory.Delete(recordFolder);
                check("catalog install: Observe reads a folder where a file was expected as not a file, never absent (" + folderSeen + ")",
                      folderSeen.State == CatalogFileState.NotAFile);
                CatalogFileObservation heldSeen;
                using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    heldSeen = CatalogFiles.Observe(file);
                check("catalog install: Observe reads a file another program holds as in use, never absent (" + heldSeen + ")",
                      heldSeen.State == CatalogFileState.Unreadable && heldSeen.InUse);

                CatalogFolderOpen open = CatalogFiles.OpenFolder(library, "fox");
                check("catalog install: WITNESS the scratch member folder is held (" + open.Result + (open.Reason.Length > 0 ? ": " + open.Reason : "") + ")",
                      open.Folder != null && open.Result == CatalogActResult.Done);
                if (open.Folder == null) return;
                using (CatalogFolder fox = open.Folder)
                {
                    // RemoveIfUnchanged: through the handle that proved the bytes.
                    clean();
                    put(a);
                    CatalogAct wrong = fox.RemoveIfUnchanged("animations.xml", shaB);
                    check("catalog install: RemoveIfUnchanged keeps a file whose bytes are not the ones it was given (" + wrong + ")",
                          wrong.Result == CatalogActResult.Changed && wrong.Now != null && wrong.Now.Hash == shaA && Sha(file) == shaA);
                    clean();
                    put(a);
                    CatalogAct right = fox.RemoveIfUnchanged("animations.xml", shaA);
                    CatalogAct again = fox.RemoveIfUnchanged("animations.xml", shaA);
                    check("catalog install: RemoveIfUnchanged removes a file holding the bytes it was given, then finds it already absent (" + right + "; " + again + ")",
                          right.Result == CatalogActResult.Done && again.Result == CatalogActResult.AlreadyAbsent && Names(folder) == "");
                    clean();
                    put(a);
                    CatalogAct inUse;
                    using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        inUse = fox.RemoveIfUnchanged("animations.xml", shaA);
                    check("catalog install: RemoveIfUnchanged leaves a file another program holds open, as in use (" + inUse + ")",
                          inUse.Result == CatalogActResult.InUse && Sha(file) == shaA);
                    string stampFolder = Path.Combine(folder, "catalog.sha256");
                    Directory.CreateDirectory(stampFolder);
                    CatalogAct notAFile = fox.RemoveIfUnchanged("catalog.sha256", shaA);
                    bool stampFolderKept = Directory.Exists(stampFolder);
                    Directory.Delete(stampFolder);
                    check("catalog install: RemoveIfUnchanged refuses a folder where a file was expected and leaves it (" + notAFile + ")",
                          notAFile.Result == CatalogActResult.NotAFile && stampFolderKept);

                    // RenameIfUnchanged: the record set-aside's primitive.
                    clean();
                    put(a);
                    CatalogAct renameWrong = fox.RenameIfUnchanged("animations.xml", shaB, "animations.xml.damaged");
                    bool wrongKept = Sha(file) == shaA && Names(folder) == "animations.xml";
                    CatalogAct renameRight = fox.RenameIfUnchanged("animations.xml", shaA, "animations.xml.damaged");
                    check("catalog install: RenameIfUnchanged with a wrong expected sha renames nothing; WITNESS with the right one it renames (" +
                          renameWrong + "; " + renameRight + ")",
                          renameWrong.Result == CatalogActResult.Changed && wrongKept &&
                          renameRight.Result == CatalogActResult.Done && Sha(file + ".damaged") == shaA && Names(folder) == "animations.xml.damaged");
                    put(b);
                    CatalogAct renameOnto = fox.RenameIfUnchanged("animations.xml", shaB, "animations.xml.damaged");
                    check("catalog install: RenameIfUnchanged never renames over an existing name (" + renameOnto + ")",
                          renameOnto.Result == CatalogActResult.Exists && Sha(file) == shaB && Sha(file + ".damaged") == shaA);
                    File.Delete(file + ".damaged");

                    // WriteIfUnchanged: the last check, create-new, the verified backup, and the bytes the user keeps.
                    clean();
                    put(a);
                    CatalogFileObservation seenA = fox.Observe("animations.xml");
                    put(b);
                    CatalogAct stale = fox.WriteIfUnchanged("animations.xml", c, seenA, true, null);
                    check("catalog install: WriteIfUnchanged writes nothing over a file that changed since it was looked at (" + stale + "; " + Names(folder) + ")",
                          stale.Result == CatalogActResult.Changed && stale.Kept == null && Sha(file) == shaB && Names(folder) == "animations.xml");

                    clean();
                    CatalogFileObservation none = fox.Observe("animations.xml");
                    CatalogAct created = fox.WriteIfUnchanged("animations.xml", a, none, false, null);
                    string late = Path.Combine(folder, "late.xml");
                    CatalogAct appeared = fox.WriteIfUnchanged("late.xml", c, none, false,
                        new CatalogWriteHooks { Race = delegate (string target) { File.WriteAllBytes(late, b); } });
                    check("catalog install: WriteIfUnchanged over an absent file creates it, and never over a file that appears before the write (" +
                          created + "; " + appeared + ")",
                          none.State == CatalogFileState.Absent && created.Result == CatalogActResult.Done && Sha(file) == shaA &&
                          appeared.Result == CatalogActResult.Changed && Sha(late) == shaB && Names(folder) == "animations.xml, late.xml");
                    clean();
                    put(a);
                    CatalogFileObservation proven = fox.Observe("animations.xml");
                    var intents = new List<CatalogReplaceIntent>();
                    CatalogAct replaced = fox.WriteIfUnchanged("animations.xml", c, proven, true, new CatalogWriteHooks { BeforeReplace = intents.Add });
                    CatalogReplaceIntent intent = intents.Count == 1 ? intents[0] : null;
                    check("catalog install: WriteIfUnchanged replaces the app's own file, hands over its intent first, and removes the verified backup (" +
                          replaced + "; " + Names(folder) + ")",
                          replaced.Result == CatalogActResult.Done && replaced.Kept == null && Sha(file) == shaC && intent != null &&
                          intent.File == "animations.xml" && intent.Expected.Hash == shaA && intent.NewSha == shaC && intent.OldProven &&
                          intent.Backup.Length > 0 && Names(folder) == "animations.xml");

                    clean();
                    put(a);
                    CatalogFileObservation beforeRace = fox.Observe("animations.xml");
                    CatalogAct raced = fox.WriteIfUnchanged("animations.xml", c, beforeRace, true,
                        new CatalogWriteHooks { Race = delegate (string target) { File.WriteAllBytes(target, b); } });
                    check("catalog install: a file edited after the last check is kept as animations.xml.kept-1 when the replace displaces it (" +
                          raced + "; " + Names(folder) + ")",
                          raced.Result == CatalogActResult.Done && raced.Kept == "animations.xml.kept-1" && Sha(file) == shaC &&
                          Sha(file + ".kept-1") == shaB && Names(folder) == "animations.xml, animations.xml.kept-1");
                    File.Delete(file + ".kept-1");

                    clean();
                    put(a);
                    CatalogAct approved = fox.WriteIfUnchanged("animations.xml", c, fox.Observe("animations.xml"), false, null);
                    CatalogAct approvedAgain = fox.WriteIfUnchanged("animations.xml", b, fox.Observe("animations.xml"), false, null);
                    check("catalog install: replacing a file the app cannot show it wrote keeps the old bytes as .kept-n even when unchanged (" +
                          approved + "; " + approvedAgain + ")",
                          approved.Result == CatalogActResult.Done && approved.Kept == "animations.xml.kept-1" && Sha(file + ".kept-1") == shaA &&
                          approvedAgain.Result == CatalogActResult.Done && approvedAgain.Kept == "animations.xml.kept-2" &&
                          Sha(file + ".kept-2") == shaC && Sha(file) == shaB);
                    File.Delete(file + ".kept-1");
                    File.Delete(file + ".kept-2");

                    clean();
                    put(a);
                    var crashIntents = new List<CatalogReplaceIntent>();
                    string crash = null;
                    try
                    {
                        fox.WriteIfUnchanged("animations.xml", c, fox.Observe("animations.xml"), true, new CatalogWriteHooks
                        {
                            BeforeReplace = crashIntents.Add,
                            AfterReplace = delegate (string target) { throw new IOException("injected crash"); },
                        });
                    }
                    catch (IOException ex) { crash = ex.Message; }
                    string backup = crashIntents.Count == 1 ? Path.Combine(folder, crashIntents[0].Backup) : file + ".no-intent";
                    check("catalog install: a crash between a replace and its verification leaves the displaced bytes under the intent's backup name (" +
                          (crash ?? "no crash") + ")",
                          crash == "injected crash" && Sha(backup) == shaA && Sha(file) == shaC);
                    if (crashIntents.Count == 1) File.Delete(backup);

                    // Codex B's round-one review, finding 1: the replaced file is verified while the displaced bytes are still
                    // there; a target that reads back as other bytes, or cannot be read, keeps them and says Conflict.
                    clean();
                    put(a);
                    CatalogAct overwritten = fox.WriteIfUnchanged("animations.xml", c, fox.Observe("animations.xml"), true,
                        new CatalogWriteHooks { AfterReplace = delegate (string target) { File.WriteAllBytes(target, b); } });
                    bool overwrittenKept = File.Exists(file + ".kept-1") && Sha(file + ".kept-1") == shaA && Sha(file) == shaB;
                    clean();
                    put(a);
                    FileStream holder = null;
                    CatalogAct unreadableBack;
                    try
                    {
                        unreadableBack = fox.WriteIfUnchanged("animations.xml", c, fox.Observe("animations.xml"), true, new CatalogWriteHooks
                        {
                            AfterReplace = delegate (string target) { holder = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None); },
                        });
                    }
                    finally { if (holder != null) holder.Dispose(); }
                    check("catalog install: a replaced file that does not read back as written keeps the bytes it displaced and says conflict (" +
                          overwritten + "; " + unreadableBack + ")",
                          overwritten.Result == CatalogActResult.Conflict && overwritten.Kept == "animations.xml.kept-1" && overwrittenKept &&
                          unreadableBack.Result == CatalogActResult.Conflict && unreadableBack.Kept == "animations.xml.kept-1" &&
                          Sha(file + ".kept-1") == shaA && Sha(file) == shaC);

                    // Finding 2: displaced bytes that cannot be found are a conflict, for the app's own old file and for one
                    // the user agreed to have replaced alike; never Done.
                    Func<bool, CatalogAct> lose = delegate (bool ownOld)
                    {
                        clean();
                        put(a);
                        var seen = new List<CatalogReplaceIntent>();
                        return fox.WriteIfUnchanged("animations.xml", c, fox.Observe("animations.xml"), ownOld, new CatalogWriteHooks
                        {
                            BeforeReplace = seen.Add,
                            AfterReplace = delegate (string target) { File.Delete(Path.Combine(folder, seen[0].Backup)); },
                        });
                    };
                    CatalogAct lostOwn = lose(true);
                    CatalogAct lostApproved = lose(false);
                    check("catalog install: a replace whose displaced bytes cannot be found says conflict, never done (" + lostOwn + "; " + lostApproved + ")",
                          lostOwn.Result == CatalogActResult.Conflict && lostOwn.Kept == null &&
                          lostApproved.Result == CatalogActResult.Conflict && lostApproved.Kept == null &&
                          Sha(file) == shaC && Names(folder) == "animations.xml");

                    // Finding 3, inert: at the replace itself, after the intent callback, the folder the names reach must still be
                    // the held one. The binding seam answers another folder's identity once the callback has run.
                    clean();
                    put(a);
                    bool swapped = false;
                    CatalogAct rebound;
                    CatalogFiles.BindSeam = delegate (string held, string identity) { return swapped ? "elsewhere:" + identity : identity; };
                    try
                    {
                        rebound = fox.WriteIfUnchanged("animations.xml", c, fox.Observe("animations.xml"), true,
                            new CatalogWriteHooks { BeforeReplace = delegate (CatalogReplaceIntent i) { swapped = true; } });
                    }
                    finally { CatalogFiles.BindSeam = null; }
                    check("catalog install: a replace is refused when the folder its names reach is no longer the held one at the replace (" + rebound + ")",
                          rebound.Result == CatalogActResult.Unsafe && Sha(file) == shaA && Names(folder) == "animations.xml");

                    // Codex B's review of 6b9dfbf8: a kept copy is named only where the handle that renamed it proved the bytes.
                    // Displaced bytes already gone at the rename are Missing (the review's own input: an absent backup name),
                    // and bytes that changed before the rename are Unresolved, never a verified copy.
                    clean();
                    CatalogDisplaced goneAtRename = fox.KeepAs("unused-backup.replaced", "animations.xml", shaA);
                    File.WriteAllBytes(Path.Combine(folder, "moved-backup.replaced"), b);
                    CatalogDisplaced changedAtRename = fox.KeepAs("moved-backup.replaced", "animations.xml", shaA);
                    check("catalog install: a kept copy is named only when its rename proved it: absent at the rename is missing, changed is unresolved (" +
                          goneAtRename.Describe() + "; " + changedAtRename.Describe() + ")",
                          goneAtRename.Missing && goneAtRename.Name == null && !goneAtRename.Unresolved &&
                          !changedAtRename.Missing && changedAtRename.Unresolved && changedAtRename.Unverified &&
                          changedAtRename.Name == "moved-backup.replaced" && Names(folder) == "moved-backup.replaced");

                    // ...and a replace whose displaced bytes cannot be verified when they are settled says Conflict, naming
                    // them unverified, never Done (an approved file's backup held by another program at the settlement).
                    clean();
                    put(a);
                    FileStream backupHolder = null;
                    var heldIntents = new List<CatalogReplaceIntent>();
                    CatalogAct unverifiedKeep;
                    try
                    {
                        unverifiedKeep = fox.WriteIfUnchanged("animations.xml", c, fox.Observe("animations.xml"), false, new CatalogWriteHooks
                        {
                            BeforeReplace = heldIntents.Add,
                            AfterReplace = delegate (string target)
                            {
                                backupHolder = new FileStream(Path.Combine(folder, heldIntents[0].Backup), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                            },
                        });
                    }
                    finally { if (backupHolder != null) backupHolder.Dispose(); }
                    string heldBackup = heldIntents.Count == 1 ? heldIntents[0].Backup : "no intent";
                    check("catalog install: displaced bytes that cannot be verified at settlement make the replace a conflict, named unverified (" +
                          unverifiedKeep + ")",
                          unverifiedKeep.Result == CatalogActResult.Conflict && unverifiedKeep.Kept == heldBackup && unverifiedKeep.KeptUnverified &&
                          Sha(file) == shaC && Sha(Path.Combine(folder, heldBackup)) == shaA);

                    // Containment (amendment A3): the held folder cannot move, and a temporary file outside it is refused.
                    clean();
                    put(a);
                    string moved = Path.Combine(library, "fox-moved");
                    string moveSaid = "no rename tried";
                    CatalogAct heldWrite = fox.WriteIfUnchanged("animations.xml", c, fox.Observe("animations.xml"), true, new CatalogWriteHooks
                    {
                        Race = delegate (string target)
                        {
                            // Moved back at once when the move succeeds, so a mutant that lets it fails this leg alone.
                            try { Directory.Move(folder, moved); moveSaid = "renamed"; Directory.Move(moved, folder); }
                            catch (IOException ex) { moveSaid = "refused: " + ex.GetType().Name; }
                            catch (UnauthorizedAccessException ex) { moveSaid = "refused: " + ex.GetType().Name; }
                        },
                    });
                    check("catalog install: a held folder cannot be renamed during a callback, and the write lands in it (" + heldWrite + "; " + moveSaid + ")",
                          moveSaid.StartsWith("refused", StringComparison.Ordinal) && heldWrite.Result == CatalogActResult.Done &&
                          Sha(file) == shaC && !Directory.Exists(moved));

                    clean();
                    put(a);
                    CatalogAct redirected;
                    CatalogFiles.TempPathSeam = delegate (string held, string name) { return Path.Combine(outside, name); };
                    try { redirected = fox.WriteIfUnchanged("animations.xml", c, fox.Observe("animations.xml"), true, null); }
                    finally { CatalogFiles.TempPathSeam = null; }
                    check("catalog install: a temporary file redirected outside the held folder is refused and removed, and the file kept (" + redirected + ")",
                          redirected.Result == CatalogActResult.Unsafe && Sha(file) == shaA && Directory.GetFiles(outside).Length == 0 &&
                          Names(folder) == "animations.xml");
                }

                // A junction member folder, and a junction inside a member folder: never held, removed or descended.
                string linkTarget = Path.Combine(outside, "target");
                Directory.CreateDirectory(linkTarget);
                File.WriteAllBytes(Path.Combine(linkTarget, "animations.xml"), a);
                string memberLink = Path.Combine(library, "jx");
                string innerLink = Path.Combine(folder, "lnk");
                bool linked = MakeJunction(memberLink, linkTarget);
                if (linked) links.Add(memberLink);
                bool innerLinked = MakeJunction(innerLink, linkTarget);
                if (innerLinked) links.Add(innerLink);
                CatalogFolderOpen viaLink = CatalogFiles.OpenFolder(library, "jx");
                CatalogAct linkRemoved = CatalogFiles.RemoveFolderIfEmpty(library, "jx");
                List<CatalogListed> linkListed = CatalogFiles.ListFolder(library, "jx");
                if (viaLink.Folder != null) viaLink.Folder.Dispose();
                check("catalog install: a junction member folder is not held, removed or descended, and is listed as a link (" +
                      (linked ? viaLink.Result + "; " + linkRemoved.Result + "; " + linkListed.Count + " listed" : "no junction could be made") + ")",
                      linked && viaLink.Folder == null && viaLink.Result == CatalogActResult.NotAFile &&
                      linkRemoved.Result == CatalogActResult.NotAFile &&
                      linkListed.Count == 1 && linkListed[0].Path == "jx" && linkListed[0].Reason == CatalogFiles.LinkReason &&
                      Directory.Exists(memberLink) && Sha(Path.Combine(linkTarget, "animations.xml")) == shaA);

                // Finding 3, with a real link: a folder opened through a LINKED library root is written at the held folder's
                // final path. The link is pointed at a decoy library while the write is under way; nothing reaches the decoy.
                string rootLink = Path.Combine(scratch, "library-link");
                string decoyFox = Path.Combine(scratch, "decoy", "fox");
                Directory.CreateDirectory(decoyFox);
                File.WriteAllBytes(Path.Combine(decoyFox, "animations.xml"), b);
                foreach (string leftover in Directory.GetFiles(folder)) File.Delete(leftover);
                File.WriteAllBytes(file, a);
                bool rootLinked = MakeJunction(rootLink, library);
                if (rootLinked) links.Add(rootLink);
                string retargeted = "not tried";
                CatalogAct throughLink = null;
                CatalogFolderOpen viaRootLink = CatalogFiles.OpenFolder(rootLink, "fox");
                if (viaRootLink.Folder != null)
                    using (CatalogFolder linkedFox = viaRootLink.Folder)
                        throughLink = linkedFox.WriteIfUnchanged("animations.xml", c, linkedFox.Observe("animations.xml"), true, new CatalogWriteHooks
                        {
                            Race = delegate (string target)
                            {
                                try { Directory.Delete(rootLink, false); retargeted = MakeJunction(rootLink, Path.Combine(scratch, "decoy")) ? "retargeted" : "not relinked"; }
                                catch (Exception ex) { retargeted = "refused: " + ex.GetType().Name; }
                            },
                        });
                check("catalog install: a folder opened through a linked library root is written at its held final path, never through the link (" +
                      (throughLink == null ? viaRootLink.Result + ": " + viaRootLink.Reason : throughLink.ToString()) + "; " + retargeted + ")",
                      rootLinked && throughLink != null && throughLink.Result == CatalogActResult.Done && retargeted == "retargeted" &&
                      Sha(file) == shaC && Names(folder) == (innerLinked ? "animations.xml, lnk" : "animations.xml") &&
                      Sha(Path.Combine(decoyFox, "animations.xml")) == shaB && Names(decoyFox) == "animations.xml");
                // Isolated: whatever that leg's operation left in the folder (a mutant's orphaned temporary file) goes now, so
                // the listing below starts from its own known contents and a mutant fails the leg above alone.
                foreach (string leftover in Directory.GetFiles(folder)) File.Delete(leftover);
                File.WriteAllBytes(file, c);

                // ListFolder: every entry by its library path, folders descended through held handles, links not followed.
                File.WriteAllText(Path.Combine(folder, "notes.txt"), "mine");
                Directory.CreateDirectory(Path.Combine(folder, "sub"));
                File.WriteAllText(Path.Combine(folder, "sub", "deep.txt"), "mine too");
                Directory.CreateDirectory(Path.Combine(folder, "empty"));
                var listedText = new List<string>();
                foreach (CatalogListed entry in CatalogFiles.ListFolder(library, "fox"))
                    listedText.Add(entry.Path + (entry.Folder ? "/" : "") + (entry.Reason.Length > 0 ? " [" + entry.Reason + "]" : ""));
                string listing = string.Join(", ", listedText.ToArray());
                check("catalog install: ListFolder lists every entry by its library path, into folders and not through links (" + listing + ")",
                      innerLinked && listing == "fox\\animations.xml, fox\\empty/, fox\\lnk/ [" + CatalogFiles.LinkReason + "], fox\\notes.txt, fox\\sub\\deep.txt");

                // RemoveFolderIfEmpty: only an empty folder, never a name that is not a library folder.
                CatalogAct notEmpty = CatalogFiles.RemoveFolderIfEmpty(library, "fox");
                Directory.CreateDirectory(Path.Combine(library, "empty"));
                CatalogAct emptied = CatalogFiles.RemoveFolderIfEmpty(library, "empty");
                CatalogAct emptiedAgain = CatalogFiles.RemoveFolderIfEmpty(library, "empty");
                CatalogFolderOpen escape = CatalogFiles.OpenFolder(library, "..");
                check("catalog install: RemoveFolderIfEmpty removes only an empty folder, and no name outside the library is opened (" +
                      notEmpty.Result + "; " + emptied.Result + "; " + emptiedAgain.Result + "; " + escape.Result + ")",
                      notEmpty.Result == CatalogActResult.NotEmpty && Directory.Exists(folder) && emptied.Result == CatalogActResult.Done &&
                      !Directory.Exists(Path.Combine(library, "empty")) && emptiedAgain.Result == CatalogActResult.AlreadyAbsent &&
                      escape.Folder == null && escape.Result == CatalogActResult.Unsafe);
            }
            finally
            {
                CatalogFiles.TempPathSeam = null;
                // Each junction goes by name, never through a recursive delete that could reach its target.
                foreach (string link in links) { try { Directory.Delete(link, false); } catch (Exception) { } }
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch (Exception) { }
                check("catalog install: the file primitives' scratch folder was removed", !Directory.Exists(scratch));
            }
        }

        private static string Validity(byte[] bytes, out XmlData.RootNode root, out string error)
        {
            bool ok = CompanionXmlValidator.TryParse(new UTF8Encoding(false).GetString(bytes), out root, out error);
            if (!ok) root = null;
            return ok ? "valid" : error;
        }

        private static string Describe(Dictionary<string, string> ids)
        {
            var parts = new List<string>();
            foreach (KeyValuePair<string, string> pair in ids) parts.Add(pair.Key + "=" + pair.Value);
            return string.Join(", ", parts.ToArray());
        }

        private static string State(Dictionary<string, CompanionFreshness> stale)
        {
            var parts = new List<string>();
            foreach (KeyValuePair<string, CompanionFreshness> pair in stale) parts.Add(pair.Key + " " + pair.Value);
            return parts.Count == 0 ? "none stale" : string.Join(", ", parts.ToArray());
        }
    }
}
