using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DesktopAICompanion
{
    /// <summary>
    /// --catalog-selftest's checks of a catalog companion's tick variant (N-shipped-shimeji-tick-01): the parser keeps an
    /// entry whose variant it refuses, the floor decides which file set a host installs, and the install, freshness,
    /// replace and uninstall rules hold on a scratch library with a SYNTHETIC two-member pack (the security self-test's
    /// tick fixture on the bundled pet's sheet, given a pack header). Nothing here touches the user's library, the network
    /// or a skin from the catalog. Every label starts "tick variant:" so `--only=bl/c` mutation cases name them by part.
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
            byte[] main = utf8.GetBytes(Doc(classic, MainKey, "main", PackId));
            byte[] helper = utf8.GetBytes(Doc(classic, HelperKey, "helper", PackId));
            byte[] edited = utf8.GetBytes(Doc(classic, HelperKey, "helper", PackId) + "\n<!-- edited -->");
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
                Action clear = delegate { foreach (string d in Directory.GetDirectories(library)) Directory.Delete(d, true); };
                // Every leg below starts from a known library (clear, or a fresh complete install), so a leg's failure
                // cannot reach the next one and a mutation names only the legs it breaks.
                Action reset = delegate
                {
                    clear();
                    CatalogTickInstall.Install(plan(variant), bytes, false, false, library, null, null);
                };
                Func<string, string, string, byte[]> other = delegate (string member, string role, string pack)
                { return utf8.GetBytes(Doc(classic, member, role, pack)); };
                Action<string, byte[]> place = delegate (string id, byte[] data)
                {
                    Directory.CreateDirectory(Path.Combine(library, id));
                    File.WriteAllBytes(Path.Combine(library, id, "animations.xml"), data);
                };

                // Ids: the main member is the catalog id; another member gets Studio's slug, unique against every folder
                // in the library and the bundled companions.
                TickInstallPlan fresh = plan(variant);
                Directory.CreateDirectory(Path.Combine(bundled, "dp-tickpet-helper-b"));
                TickInstallPlan shadowed = plan(variant);
                Directory.Delete(Path.Combine(bundled, "dp-tickpet-helper-b"), true);
                check("tick variant: the main member takes the catalog id and another member Studio's slug, unique against bundled ids (" +
                      fresh.IdOf(HelperKey) + "; " + shadowed.IdOf(HelperKey) + ")",
                      fresh.IdOf(MainKey) == "dp-tickpet" && fresh.IdOf(HelperKey) == "dp-tickpet-helper-b" &&
                      shadowed.IdOf(HelperKey) == "dp-tickpet-helper-b-2" && fresh.Conflicts.Count == 0 && fresh.Edited.Count == 0);

                // Checks on the downloaded bytes, before anything is written.
                check("tick variant: WITNESS the synthetic pack passes the member checks (" +
                      (CatalogTickInstall.CheckMembers(variant, bytes) ?? "accepted") + ")",
                      CatalogTickInstall.CheckMembers(variant, bytes) == null);
                var swapped = new Dictionary<string, byte[]>(bytes);
                swapped[HelperKey] = other("Helper_C", "helper", PackId);
                string swappedSaid = CatalogTickInstall.CheckMembers(variant, swapped);
                check("tick variant: a file listed under another member's key is refused (" + swappedSaid + ")",
                      swappedSaid != null && swappedSaid.IndexOf("is member 'Helper_C'", StringComparison.Ordinal) >= 0);
                var foreign = new Dictionary<string, byte[]>(bytes);
                foreign[HelperKey] = other(HelperKey, "helper", "another-pack");
                string foreignSaid = CatalogTickInstall.CheckMembers(variant, foreign);
                check("tick variant: a member of another pack is refused (" + foreignSaid + ")",
                      foreignSaid != null && foreignSaid.IndexOf("is in pack 'another-pack'", StringComparison.Ordinal) >= 0);
                var demoted = new Dictionary<string, byte[]>(bytes);
                demoted[MainKey] = other(MainKey, "form", PackId);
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

                // A classic install first: what someone who already has the companion holds.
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

                // The install over it: the record opened first, the other member, the main member last, each with its stamp,
                // then the record committed with what was written.
                TickInstallOutcome first = CatalogTickInstall.Install(plan(variant), bytes, false, false, library, null, null);
                CatalogPackRecord record = CatalogTickInstall.ReadRecord("dp-tickpet", library);
                check("tick variant: the other members are written first and the main member last (" +
                      string.Join(", ", first.Written.ToArray()) + (first.Error != null ? "; " + first.Error : "") + ")",
                      first.Complete && first.Written.Count == 2 && first.Written[0] == "dp-tickpet-helper-b" && first.Written[1] == "dp-tickpet");
                check("tick variant: each member is written byte for byte with its stamp, and the record holds what was written",
                      Hash(library, "dp-tickpet") == variant.Members[0].Sha256 && Hash(library, "dp-tickpet-helper-b") == variant.Members[1].Sha256 &&
                      CompanionProvenance.ReadStamp(Path.Combine(library, "dp-tickpet-helper-b")) == variant.Members[1].Sha256 &&
                      record != null && record.Pending == null && record.Pack == PackId && record.Members.Count == 2 &&
                      record.Members[1].Id == "dp-tickpet-helper-b" && record.Members[1].Sha256 == variant.Members[1].Sha256);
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
                string helperSha = variant.Members[1].Sha256;
                variant.Members[1].Sha256 = new string('e', 64);
                CompanionFreshness movedOn = CatalogTickInstall.Freshness(plan(variant), library);
                variant.Members[1].Sha256 = helperSha;
                string helperFile = Path.Combine(library, "dp-tickpet-helper-b", "animations.xml");
                File.WriteAllBytes(helperFile, edited);
                CompanionFreshness changed = CatalogTickInstall.Freshness(plan(variant), library);
                File.Delete(helperFile);
                CompanionFreshness gone = CatalogTickInstall.Freshness(plan(variant), library);
                check("tick variant: a pack member the catalog moved on, edited or missing makes the entry stale (" +
                      movedOn + ", " + changed + ", " + gone + ")",
                      movedOn == CompanionFreshness.UpdateAvailable && changed == CompanionFreshness.LocallyModified &&
                      gone == CompanionFreshness.UpdateAvailable);

                // An update of the same pack over a complete install writes every member again under the id the record
                // gives it and removes none.
                reset();
                TickInstallOutcome again = CatalogTickInstall.Install(plan(variant), bytes, false, false, library, null, null);
                check("tick variant: an update to the same pack writes every member again under its id and removes none (" +
                      string.Join(", ", again.Written.ToArray()) + "; removed " + again.Removed.Count + ")",
                      again.Complete && again.Written.Count == 2 && again.Removed.Count == 0 && again.Written.Contains("dp-tickpet-helper-b") &&
                      File.Exists(helperFile) && CatalogTickInstall.Freshness(plan(variant), library) == CompanionFreshness.UpToDate);

                // A release that only drops a member: the left-over member is an update, and the update removes it.
                var mainOnly = new List<KeyValuePair<string, byte[]>> { new KeyValuePair<string, byte[]>(MainKey, main) };
                CatalogTickVariant dropped = VariantOf("1.13.0", PackId, mainOnly);
                reset();
                CompanionFreshness leftOver = CatalogTickInstall.Freshness(plan(dropped), library);
                TickInstallOutcome pruned = CatalogTickInstall.Install(plan(dropped), BytesOf(mainOnly), false, false, library, null, null);
                check("tick variant: a release that drops a member is an update, and it removes the member this entry installed (" +
                      leftOver + "; removed " + string.Join(", ", pruned.Removed.ToArray()) + ")",
                      leftOver == CompanionFreshness.UpdateAvailable && pruned.Complete && pruned.Removed.Count == 1 &&
                      !Directory.Exists(Path.Combine(library, "dp-tickpet-helper-b")) &&
                      CatalogTickInstall.Freshness(plan(dropped), library) == CompanionFreshness.UpToDate);

                // ...but an EDITED member it drops is the user's: kept unless they agree, and the entry reads as edited.
                reset();
                File.WriteAllBytes(helperFile, edited);
                TickInstallPlan editedPlan = plan(dropped);
                TickInstallOutcome kept = CatalogTickInstall.Install(editedPlan, BytesOf(mainOnly), false, false, library, null, null);
                check("tick variant: an edited member a release drops is kept without consent, and the entry reads as edited (" +
                      string.Join(", ", editedPlan.Edited.ToArray()) + "; " + CatalogTickInstall.Freshness(editedPlan, library) + "; " +
                      (kept.Refusal ?? "no refusal") + ")",
                      editedPlan.Edited.Count == 1 && editedPlan.Edited[0] == "dp-tickpet-helper-b" && kept.Refusal != null &&
                      kept.Written.Count == 0 && CompanionProvenance.HashFile(helperFile) == CompanionProvenance.HashBytes(edited) &&
                      CatalogTickInstall.Freshness(editedPlan, library) == CompanionFreshness.LocallyModified);
                TickInstallOutcome agreed = CatalogTickInstall.Install(plan(dropped), BytesOf(mainOnly), true, false, library, null, null);
                check("tick variant: WITNESS with the user's consent the edited member is removed",
                      agreed.Complete && !Directory.Exists(Path.Combine(library, "dp-tickpet-helper-b")));

                // A member edited AFTER the plan was made is still kept by the removal itself.
                reset();
                TickInstallPlan stale = plan(dropped);
                File.WriteAllBytes(helperFile, edited);
                TickInstallOutcome late = CatalogTickInstall.Install(stale, BytesOf(mainOnly), false, false, library, null, null);
                check("tick variant: a member edited after the plan was made is kept by the removal and the install stays open (" +
                      (late.Error ?? "no error") + ")",
                      !late.Complete && late.Error != null && File.Exists(helperFile) &&
                      CompanionProvenance.HashFile(helperFile) == CompanionProvenance.HashBytes(edited) &&
                      CatalogTickInstall.HasPending("dp-tickpet", library));

                // A new download beside the same pack installed by Companion Studio, one copy sorting before the catalog id
                // and one after, the latter edited: refused and left byte for byte, unless the user chooses to migrate.
                clear();
                place("aa-studio-main", main);
                place("zz-studio-helper", edited);
                TickInstallPlan beside = plan(variant);
                TickInstallOutcome refusedBeside = CatalogTickInstall.Install(beside, bytes, false, false, library, null, null);
                check("tick variant: a new download beside a Companion Studio install of the pack is refused and touches nothing (" +
                      string.Join(", ", beside.Conflicts.ToArray()) + "; " + (refusedBeside.Refusal ?? "no refusal") + ")",
                      beside.Conflicts.Count == 2 && beside.Conflicts.Contains("aa-studio-main") && beside.Conflicts.Contains("zz-studio-helper") &&
                      refusedBeside.Refusal != null && !Directory.Exists(Path.Combine(library, "dp-tickpet")) &&
                      Hash(library, "aa-studio-main") == CompanionProvenance.HashBytes(main) &&
                      Hash(library, "zz-studio-helper") == CompanionProvenance.HashBytes(edited));
                TickInstallOutcome migrated = CatalogTickInstall.Install(plan(variant), bytes, false, true, library, null, null);
                CompanionPackIndex after = CompanionCatalog.PackIndexFrom(library, bundled);
                check("tick variant: WITNESS when the user chooses to migrate, the Studio copies go and the index resolves to this install",
                      migrated.Complete && !Directory.Exists(Path.Combine(library, "aa-studio-main")) &&
                      !Directory.Exists(Path.Combine(library, "zz-studio-helper")) &&
                      after.Find(PackId, MainKey).TypeId == "dp-tickpet" && after.Find(PackId, HelperKey).TypeId == "dp-tickpet-helper-b");

                // An unrelated duplicate of a member appearing beside an installed entry: the update refuses and keeps it.
                reset();
                place("copy-of-helper", helper);
                TickInstallPlan duplicate = plan(variant);
                TickInstallOutcome refusedDuplicate = CatalogTickInstall.Install(duplicate, bytes, false, false, library, null, null);
                check("tick variant: an update beside an unrelated duplicate of a member is refused, keeps it, and reads as shadowed (" +
                      string.Join(", ", duplicate.Conflicts.ToArray()) + "; " + CatalogTickInstall.Freshness(duplicate, library) + ")",
                      duplicate.Conflicts.Count == 1 && duplicate.Conflicts[0] == "copy-of-helper" && refusedDuplicate.Refusal != null &&
                      File.Exists(Path.Combine(library, "copy-of-helper", "animations.xml")) &&
                      CatalogTickInstall.Freshness(duplicate, library) == CompanionFreshness.Shadowed);

                // A failure on the LAST write (the main member): the record stays open, the entry reads as incomplete, and a
                // retry writes the same ids and finishes.
                clear();
                TickInstallOutcome failedMain = CatalogTickInstall.Install(plan(variant), bytes, false, false, library, null,
                    delegate (string step) { if (step == "write:dp-tickpet") throw new IOException("injected failure"); });
                CompanionFreshness afterFailure = CatalogTickInstall.Freshness(plan(variant), library);
                TickInstallOutcome retried = CatalogTickInstall.Install(plan(variant), bytes, false, false, library, null, null);
                check("tick variant: a failure on the last write leaves the install open, and a retry writes the same ids and finishes (" +
                      afterFailure + "; " + string.Join(", ", retried.Written.ToArray()) + ")",
                      !failedMain.Complete && afterFailure == CompanionFreshness.Incomplete && retried.Complete &&
                      retried.Written.Count == 2 && retried.Written[0] == "dp-tickpet-helper-b" &&
                      !Directory.Exists(Path.Combine(library, "dp-tickpet-helper-b-2")) &&
                      !CatalogTickInstall.HasPending("dp-tickpet", library) &&
                      CatalogTickInstall.Freshness(plan(variant), library) == CompanionFreshness.UpToDate);

                // A failure on CLEANUP after a renamed pack's new main is written: the old member stays named in the open
                // record, so the retry removes it, although the main member's header no longer names the old pack.
                reset();
                var renamedMembers = new List<KeyValuePair<string, byte[]>>
                {
                    new KeyValuePair<string, byte[]>(MainKey, other(MainKey, "main", "synthetic-pack-02")),
                    new KeyValuePair<string, byte[]>("Helper_C", other("Helper_C", "helper", "synthetic-pack-02")),
                };
                CatalogTickVariant renamed = VariantOf("1.13.0", "synthetic-pack-02", renamedMembers);
                var removedSeen = new List<string>();
                TickInstallOutcome failedCleanup = CatalogTickInstall.Install(plan(renamed), BytesOf(renamedMembers), false, false, library,
                    delegate (string id) { removedSeen.Add(id); },
                    delegate (string step) { if (step == "remove:dp-tickpet-helper-b") throw new IOException("injected failure"); });
                CompanionFreshness openCleanup = CatalogTickInstall.Freshness(plan(renamed), library);
                TickInstallOutcome finished = CatalogTickInstall.Install(plan(renamed), BytesOf(renamedMembers), false, false, library,
                    delegate (string id) { removedSeen.Add(id); }, null);
                check("tick variant: a failure on cleanup keeps the old member in the open record, and the retry removes it (" +
                      openCleanup + "; removed " + string.Join(", ", finished.Removed.ToArray()) + ")",
                      !failedCleanup.Complete && openCleanup == CompanionFreshness.Incomplete && finished.Complete &&
                      finished.Removed.Count == 1 && finished.Removed[0] == "dp-tickpet-helper-b" && removedSeen.Count == 1 &&
                      !Directory.Exists(Path.Combine(library, "dp-tickpet-helper-b")) &&
                      File.Exists(Path.Combine(library, "dp-tickpet-helper-c", "animations.xml")) &&
                      CatalogTickInstall.Freshness(plan(renamed), library) == CompanionFreshness.UpToDate);

                // Uninstall: only what the record names, the members first; a failure part way leaves the main member and its
                // record, and the next attempt finishes. A same-pack folder the entry did not install is never named.
                reset();
                place("aa-foreign-copy", other("Spare", "helper", PackId));
                TickInstallPlan uninstall = CatalogTickInstall.PlanUninstall("dp-tickpet", library);
                TickInstallOutcome halfway = CatalogTickInstall.RemovePartners(uninstall, library, null,
                    delegate (string step) { if (step == "remove:dp-tickpet-helper-b") throw new IOException("injected failure"); });
                bool afterHalfway = File.Exists(Path.Combine(library, "dp-tickpet", "animations.xml")) && File.Exists(helperFile) &&
                    CatalogTickInstall.PlanUninstall("dp-tickpet", library).Removals.Count == 1;
                TickInstallOutcome rest = CatalogTickInstall.RemovePartners(CatalogTickInstall.PlanUninstall("dp-tickpet", library), library, null, null);
                check("tick variant: an uninstall removes only the members the record names, and one that fails part way is finished by the next (" +
                      string.Join(", ", uninstall.Removals.ConvertAll(f => f.Id).ToArray()) + "; removed " + string.Join(", ", rest.Removed.ToArray()) + ")",
                      uninstall.Removals.Count == 1 && uninstall.Removals[0].Id == "dp-tickpet-helper-b" && !halfway.Complete && afterHalfway &&
                      rest.Complete && rest.Removed.Count == 1 && !File.Exists(helperFile) &&
                      File.Exists(Path.Combine(library, "aa-foreign-copy", "animations.xml")) &&
                      !File.Exists(Path.Combine(library, "dp-tickpet", CatalogTickInstall.RecordFileName)));

                // Back to the classic file: the record's other members go after the classic write, and the record with them.
                reset();
                TickInstallPlan toClassic = CatalogTickInstall.PlanClassic(pet, library, bundled);
                CatalogTickInstall.Open(toClassic, false, false, library);
                File.WriteAllBytes(Path.Combine(classicDir, "animations.xml"), classicBytes);
                var back = new TickInstallOutcome();
                CatalogTickInstall.Finish(toClassic, false, library, null, null, back);
                check("tick variant: going back to the classic file removes the members the record names, and the record (" +
                      string.Join(", ", back.Removed.ToArray()) + ")",
                      back.Complete && back.Removed.Count == 1 && back.Removed[0] == "dp-tickpet-helper-b" && !File.Exists(helperFile) &&
                      !File.Exists(Path.Combine(classicDir, CatalogTickInstall.RecordFileName)) &&
                      File.Exists(Path.Combine(classicDir, "animations.xml")));
            }
            finally
            {
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch (Exception) { }
                check("tick variant: the scratch library was removed", !Directory.Exists(scratch));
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
