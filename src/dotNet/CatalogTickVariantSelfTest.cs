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
    internal static partial class CatalogTickVariantSelfTest
    {
        private const string PetUrlBase = "https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/Companions/";
        private const string PackId = "synthetic-pack-01";
        private const string MainKey = "Alpha One";
        private const string HelperKey = "Helper_B";

        internal static void Run(Action<string, bool> check, Action<string> note)
        {
            try { Parsing(check); }
            catch (Exception ex) { check("tick variant: the parse checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            try { Floors(check); }
            catch (Exception ex) { check("tick variant: the floor checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            try { HotspotCulture(check); }
            catch (Exception ex) { check("tick variant: the hotspot culture checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            try { Library(check); }
            catch (Exception ex) { check("tick variant: the library checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            try { Files(check); }
            catch (Exception ex) { check("catalog install: the file primitive checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            try { GalleryFileAccess(check, false, note); }
            catch (Exception ex) { check("gallery file access: " + ex.GetType().Name + ": " + ex.Message, false); }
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

        // ---- a member's hotspot pairs, whatever the user's culture (N-audit-1201-F-C42) ----------------------------------

        /// <summary>
        /// Every downloaded member is validated before it is installed (CheckMembers), and a tick member's hotspot "x,y" must
        /// be read there as the emitter writes it and the compiler reads it: in the invariant culture. Culture witnesses
        /// first (ar-EG's own parse refuses an ASCII "-8", sv-SE's reads a U+2212 "-8"), set on this thread only and put
        /// back in a finally. One check per coordinate, so reverting either parse fails its own.
        /// </summary>
        private static void HotspotCulture(Action<string, bool> check)
        {
            XmlData.RootNode classic;
            string error;
            if (!CompanionXmlValidator.TryParse(Properties.Resources.animations, out classic, out error))
            {
                check("tick variant: the bundled pet parses, so the hotspot documents can be built (" + error + ")", false);
                return;
            }
            Func<string, string> withHotspot = delegate (string origin)
            {
                XmlData.RootNode r = SecuritySelfTest.TickFixture(classic);
                r.Header.Features += " hotspots";
                r.Animations.Animation[2].Act.Variants.Variant[0].Hotspots = new XmlData.HotspotsNode
                {
                    Hotspot = new[] { new XmlData.HotspotNode { Shape = "rect", Origin = origin, Size = "16,16" } },
                };
                return SecuritySelfTest.Serialize(r);
            };
            // Null when the document is valid under <culture>, else the validator's refusal.
            Func<string, string, string> under = delegate (string culture, string origin)
            {
                System.Globalization.CultureInfo before = System.Globalization.CultureInfo.CurrentCulture;
                try
                {
                    System.Globalization.CultureInfo.CurrentCulture = culture.Length == 0
                        ? System.Globalization.CultureInfo.InvariantCulture : System.Globalization.CultureInfo.GetCultureInfo(culture);
                    XmlData.RootNode parsed;
                    string refusal;
                    return CompanionXmlValidator.TryParse(withHotspot(origin), out parsed, out refusal) ? null : (refusal ?? "refused");
                }
                finally { System.Globalization.CultureInfo.CurrentCulture = before; }
            };
            string minus = ((char)0x2212).ToString();
            bool arabicRefuses, swedishReads;
            System.Globalization.CultureInfo saved = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                int ignored;
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("ar-EG");
                arabicRefuses = !int.TryParse("-8", out ignored);
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("sv-SE");
                swedishReads = int.TryParse(minus + "8", out ignored) && ignored == -8;
            }
            finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
            string plainInvariant = under("", "8,8"), plainArabic = under("ar-EG", "8,8"), plainSwedish = under("sv-SE", "8,8");
            check("tick variant: WITNESS ar-EG's own parse refuses an ASCII -8, sv-SE's reads a U+2212 -8, and a hotspot at 8,8 validates under both (" +
                  (plainInvariant ?? "valid") + "; " + (plainArabic ?? "valid") + "; " + (plainSwedish ?? "valid") + ")",
                  arabicRefuses && swedishReads && plainInvariant == null && plainArabic == null && plainSwedish == null);
            const string named = "has a hotspot whose origin or size is not 'x,y'";
            string arabicX = under("ar-EG", "-8,0"), swedishX = under("sv-SE", minus + "8,0");
            check("tick variant: a hotspot x of -8 validates under ar-EG, and one written with U+2212 is refused by name under sv-SE (" +
                  (arabicX ?? "valid") + "; " + (swedishX ?? "valid") + ")",
                  arabicX == null && swedishX != null && swedishX.IndexOf(named, StringComparison.Ordinal) >= 0);
            string arabicY = under("ar-EG", "0,-8"), swedishY = under("sv-SE", "0," + minus + "8");
            check("tick variant: a hotspot y of -8 validates under ar-EG, and one written with U+2212 is refused by name under sv-SE (" +
                  (arabicY ?? "valid") + "; " + (swedishY ?? "valid") + ")",
                  arabicY == null && swedishY != null && swedishY.IndexOf(named, StringComparison.Ordinal) >= 0);
            check("tick variant: the hotspot checks put the thread's culture back (" + System.Globalization.CultureInfo.CurrentCulture.Name + ")",
                  System.Globalization.CultureInfo.CurrentCulture.Equals(saved));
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

        /// <summary>The synthetic two-member pack (a main member and Helper_B) under <paramref name="entryId"/>, built as
        /// <see cref="Library"/> builds its own, for the pane's legs (WpfOptionsSelfTest, N-audit-1201-F-C36 round 3).
        /// Null, with no bytes, when the bundled pet does not parse.</summary>
        internal static CatalogCompanion SyntheticPet(string entryId, out Dictionary<string, byte[]> bytes)
        {
            bytes = null;
            XmlData.RootNode classic;
            string error;
            if (!CompanionXmlValidator.TryParse(Properties.Resources.animations, out classic, out error)) return null;
            var utf8 = new UTF8Encoding(false);
            var members = new List<KeyValuePair<string, byte[]>>
            {
                new KeyValuePair<string, byte[]>(MainKey, utf8.GetBytes(Doc(classic, MainKey, "main", PackId))),
                new KeyValuePair<string, byte[]>(HelperKey, utf8.GetBytes(Doc(classic, HelperKey, "helper", PackId))),
            };
            bytes = BytesOf(members);
            return new CatalogCompanion
            {
                Id = entryId, Name = entryId, Url = PetUrlBase + entryId + "/animations.xml", Sha256 = new string('d', 64), Bytes = 9,
                Tick = VariantOf("1.13.0", PackId, members),
            };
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
                CatalogTickInstall.ResetForSelfTest();
                CatalogTickVariant variant = VariantOf("1.13.0", PackId, members);
                var pet = new CatalogCompanion { Id = "dp-tickpet", Name = "Tick pet", Url = PetUrlBase + "dp-tickpet/animations.xml",
                    Sha256 = new string('d', 64), Bytes = 9, Tick = variant };
                Dictionary<string, byte[]> bytes = BytesOf(members);
                Func<CatalogTickVariant, TickInstallPlan> plan = delegate (CatalogTickVariant v) { return CatalogTickInstall.PlanInstall(pet, v, library, bundled, true); };
                // run: no yes to any question (a plan that needs one is refused); agreed: yes to exactly that plan's questions.
                Func<TickInstallPlan, Dictionary<string, byte[]>, CatalogSeams, TickInstallOutcome> run = delegate (TickInstallPlan p, Dictionary<string, byte[]> b, CatalogSeams s)
                { return CatalogTickInstall.Execute(p, b, CatalogConsent.None, library, bundled, s); };
                Func<TickInstallPlan, Dictionary<string, byte[]>, CatalogSeams, TickInstallOutcome> agreed = delegate (TickInstallPlan p, Dictionary<string, byte[]> b, CatalogSeams s)
                { return CatalogTickInstall.Execute(p, b, CatalogConsent.To(p), library, bundled, s); };
                Func<string, CatalogSeams> faultAt = delegate (string at)
                { return new CatalogSeams { Fault = delegate (string step) { if (step == at) throw new IOException("injected failure at " + at); } }; };
                Action clear = delegate { CatalogTickInstall.ResetForSelfTest(); foreach (string d in Directory.GetDirectories(library)) Directory.Delete(d, true); };
                // Every leg below starts from a known library (clear, or a fresh complete install), so a leg's failure
                // cannot reach the next one and a mutation names only the legs it breaks.
                Action reset = delegate { clear(); run(plan(variant), bytes, null); };
                Action<string, byte[]> place = delegate (string id, byte[] data)
                {
                    Directory.CreateDirectory(Path.Combine(library, id));
                    File.WriteAllBytes(Path.Combine(library, id, "animations.xml"), data);
                };
                string mainDir = Path.Combine(library, "dp-tickpet");
                string helperDir = Path.Combine(library, "dp-tickpet-helper-b");
                string helperFile = Path.Combine(helperDir, "animations.xml");
                string recordFile = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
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
                      shadowed.IdOf(HelperKey) == "dp-tickpet-helper-b-2" && fresh.Shadowed.Count == 0 && fresh.Questions.Count == 0);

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

                // A classic install first, as master wrote it: the file and its stamp (design 1.2, the legacy proof).
                byte[] classicBytes = utf8.GetBytes(Properties.Resources.animations);
                place("dp-tickpet", classicBytes);
                CompanionProvenance.WriteStamp(mainDir, CompanionProvenance.HashBytes(classicBytes));
                pet.Sha256 = CompanionProvenance.HashBytes(classicBytes);
                var catalog = new RemoteCatalog();
                catalog.Pets.Add(pet);
                Dictionary<string, CompanionFreshness> belowFloor = CompanionProvenance.StaleInstalled(catalog, "1.12.0", library);
                Dictionary<string, CompanionFreshness> atFloor = CompanionProvenance.StaleInstalled(catalog, "1.13.0", library);
                check("tick variant: a classic install is an update on a host that reads the variant, and current on one below its floor (" +
                      State(atFloor) + "; " + State(belowFloor) + ")",
                      atFloor.Count == 1 && atFloor["dp-tickpet"] == CompanionFreshness.UpdateAvailable && belowFloor.Count == 0);

                // The install over it: the record opened first, the other member, the main member, its stamp, the commit.
                TickInstallPlan over = plan(variant);
                TickInstallOutcome first = run(over, bytes, null);
                CatalogRecordRead record = CatalogTickInstall.ReadRecord("dp-tickpet", library);
                check("tick variant: the other members are written first and the main member last (" +
                      string.Join(", ", first.Written.ToArray()) + (first.Error != null ? "; " + first.Error : "") + (first.Refusal != null ? "; " + first.Refusal : "") + ")",
                      over.Questions.Count == 0 && first.Complete && first.Written.Count == 2 &&
                      first.Written[0] == "dp-tickpet-helper-b" && first.Written[1] == "dp-tickpet");
                check("tick variant: each member is written byte for byte, the stamp only beside the main member, and the record holds what was written",
                      Hash(library, "dp-tickpet") == variant.Members[0].Sha256 && Hash(library, "dp-tickpet-helper-b") == variant.Members[1].Sha256 &&
                      CompanionProvenance.ReadStamp(mainDir) == variant.Members[0].Sha256 && !File.Exists(Path.Combine(helperDir, "catalog.sha256")) &&
                      record.Status == CatalogRecordStatus.Valid && record.Record.Pending == null && record.Record.Installed != null &&
                      record.Record.Installed.Pack == PackId && record.Record.Installed.Variant == "tick" && record.Record.Installed.Members.Count == 2 &&
                      record.Record.Installed.Members[1].Id == "dp-tickpet-helper-b" &&
                      CatalogTickInstall.ProvenSha(record.Record, "dp-tickpet-helper-b/animations.xml") == variant.Members[1].Sha256 &&
                      CatalogTickInstall.ProvenSha(record.Record, "dp-tickpet/animations.xml") == variant.Members[0].Sha256 &&
                      record.Record.Written.TrueForAll(r => r.Proof == "write") && record.Record.Written.Count == 3);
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
                CompanionFreshness movedOn = CatalogTickInstall.Freshness(CatalogTickInstall.PlanVariant(pet, second, library, bundled), library);
                File.WriteAllBytes(helperFile, edited);
                CompanionFreshness changed = CatalogTickInstall.Freshness(CatalogTickInstall.PlanVariant(pet, variant, library, bundled), library);
                File.Delete(helperFile);
                CompanionFreshness gone = CatalogTickInstall.Freshness(CatalogTickInstall.PlanVariant(pet, variant, library, bundled), library);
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
                      CatalogTickInstall.Freshness(CatalogTickInstall.PlanVariant(pet, variant, library, bundled), library) == CompanionFreshness.UpToDate);

                // A release that only drops a member: an update, and it removes the files the entry wrote there (S3 WITNESS).
                reset();
                CompanionFreshness leftOver = CatalogTickInstall.Freshness(CatalogTickInstall.PlanVariant(pet, dropped, library, bundled), library);
                TickInstallOutcome pruned = run(plan(dropped), BytesOf(mainOnly), null);
                check("tick variant: a release that drops a member is an update, and it removes the member this entry installed (" +
                      leftOver + "; removed " + string.Join(", ", pruned.Removed.ToArray()) + ")",
                      leftOver == CompanionFreshness.UpdateAvailable && pruned.Complete && pruned.Removed.Count == 1 &&
                      !Directory.Exists(helperDir) && pruned.DroppedKeys.Count == 1 && pruned.DroppedKeys[0] == HelperKey &&
                      CatalogTickInstall.Freshness(CatalogTickInstall.PlanVariant(pet, dropped, library, bundled), library) == CompanionFreshness.UpToDate);

                // ...only the files the app wrote: a sidecar the user put in that folder stays, and so does the folder, which
                // stays a member of the entry (released, amendment A1).
                reset();
                File.WriteAllText(Path.Combine(helperDir, "notes.txt"), "mine");
                TickInstallOutcome sidecar = run(plan(dropped), BytesOf(mainOnly), null);
                CatalogRecordRead afterSidecar = CatalogTickInstall.ReadRecord("dp-tickpet", library);
                check("tick variant: removing a dropped member deletes only the catalog's files, so a sidecar and its folder stay (" +
                      string.Join(", ", Directory.Exists(helperDir) ? Directory.GetFiles(helperDir) : new string[0]) + ")",
                      sidecar.Complete && !File.Exists(helperFile) && File.Exists(Path.Combine(helperDir, "notes.txt")) && Directory.Exists(helperDir) &&
                      sidecar.Left.Exists(l => l.Path == "dp-tickpet-helper-b\\notes.txt" && l.Reason == CatalogLeftReason.NotWritten) &&
                      afterSidecar.Status == CatalogRecordStatus.Valid && afterSidecar.Record.Released.Contains("dp-tickpet-helper-b") &&
                      CatalogTickInstall.KindOf("dp-tickpet-helper-b", library).Kind == CatalogKind.Member);

                // An edit BETWEEN the question and the write: the file is observed again right before it is replaced, and the
                // change stops the update with the operation open; the user's newest bytes survive (design 4.1 item 4, w).
                reset();
                File.WriteAllBytes(helperFile, edited);
                TickInstallPlan racing = plan(second);
                var racingOut = new TickInstallOutcome();
                CatalogConsent raced = CatalogTickInstall.Ask(ref racing, delegate { return plan(second); }, library, "Tick pet",
                    delegate (string q) { File.WriteAllBytes(helperFile, editedAgain); return true; }, racingOut);
                TickInstallOutcome stopped = raced == null ? racingOut : CatalogTickInstall.Execute(racing, BytesOf(release2), raced, library, bundled, null);
                // Since round three the plan is made again under the lease before anything is written, so the edit is a
                // changed plan: nothing is written and nothing is left open.
                check("tick variant: an edit between the question and the write stops the update and keeps the newest bytes (" +
                      (stopped.Error ?? stopped.Refusal ?? "no stop") + ")",
                      raced != null && !stopped.Complete && stopped.Refusal != null && stopped.Refusal.IndexOf("changed since the plan was made", StringComparison.Ordinal) >= 0 &&
                      CompanionProvenance.HashFile(helperFile) == CompanionProvenance.HashBytes(editedAgain) &&
                      !CatalogTickInstall.HasPending("dp-tickpet", library));

                // A yes covers the observation it was given for, not the file: the same file with other bytes needs a new one.
                reset();
                File.WriteAllBytes(helperFile, edited);
                TickInstallPlan seenOnce = plan(second);
                CatalogConsent once = CatalogConsent.To(seenOnce);
                File.WriteAllBytes(helperFile, editedAgain);
                TickInstallOutcome reused = CatalogTickInstall.Execute(plan(second), BytesOf(release2), once, library, bundled, null);
                check("tick variant: a yes covers the bytes it was given for, so a later plan over other bytes is refused (" +
                      (reused.Refusal ?? "no refusal") + ")",
                      once.Count == 1 && reused.Refusal != null && reused.Refusal.IndexOf("not agreed to", StringComparison.Ordinal) >= 0 &&
                      CompanionProvenance.HashFile(helperFile) == CompanionProvenance.HashBytes(editedAgain));

                // A DAMAGED record: a repair state, never "no record"; nothing runs until the user sets it aside, and then what
                // the app can no longer show it wrote is asked about before it is replaced.
                reset();
                File.WriteAllText(recordFile, "{ not json");
                TickInstallPlan damaged = plan(variant);
                TickInstallOutcome refusedDamaged = run(damaged, bytes, null);
                string mainBefore = Hash(library, "dp-tickpet"), helperBefore = Hash(library, "dp-tickpet-helper-b");
                var repairAsked = new List<string>();
                TickInstallPlan repairing = plan(variant);
                CatalogConsent repaired = CatalogTickInstall.Ask(ref repairing, delegate { return plan(variant); }, library, "Tick pet",
                    delegate (string q) { repairAsked.Add(q); return true; }, new TickInstallOutcome());
                check("tick variant: a damaged record is a repair state that changes nothing until it is set aside, then names what it can no longer prove (" +
                      CatalogTickInstall.Freshness(CatalogTickInstall.PlanVariant(pet, variant, library, bundled), library) + "; " + (refusedDamaged.Refusal ?? "no refusal") + "; " + repairAsked.Count + " questions)",
                      damaged.RecordProblem != null && refusedDamaged.Refusal != null && refusedDamaged.Written.Count == 0 &&
                      Hash(library, "dp-tickpet") == mainBefore && Hash(library, "dp-tickpet-helper-b") == helperBefore &&
                      repairAsked.Count == 2 && repairAsked[0].IndexOf("is damaged", StringComparison.Ordinal) >= 0 &&
                      repairAsked[1].IndexOf("dp-tickpet\\animations.xml (sha256", StringComparison.Ordinal) >= 0 &&
                      File.Exists(recordFile + ".damaged") && repaired != null);

                // A hash MISSING from a row is a damaged record too, for an update and for an uninstall alike.
                reset();
                JsonObject rowed = (JsonObject)JsonNode.Parse(File.ReadAllText(recordFile));
                ((JsonObject)((JsonArray)rowed["written"])[0]).Remove("sha256");
                File.WriteAllText(recordFile, rowed.ToJsonString());
                CatalogRecordRead missingHash = CatalogTickInstall.ReadRecord("dp-tickpet", library);
                TickInstallOutcome missingUninstall = CatalogTickInstall.Uninstall("dp-tickpet", "Tick pet", library, delegate (string q) { return true; }, null);
                check("tick variant: a row without its hash makes the record damaged, for an update and an uninstall (" + missingHash.Reason + ")",
                      missingHash.Status == CatalogRecordStatus.Invalid && missingHash.Reason.IndexOf("sha256", StringComparison.Ordinal) >= 0 &&
                      plan(variant).RecordProblem != null && missingUninstall.Damaged && missingUninstall.Removed.Count == 0 &&
                      File.Exists(helperFile) && File.Exists(Path.Combine(mainDir, "animations.xml")));

                // A record that names another entry is damaged too: it is not this entry's proof.
                reset();
                JsonObject named = (JsonObject)JsonNode.Parse(File.ReadAllText(recordFile));
                named["entry"] = "someone-else";
                File.WriteAllText(recordFile, named.ToJsonString());
                CatalogRecordRead otherEntry = CatalogTickInstall.ReadRecord("dp-tickpet", library);
                check("tick variant: a record naming another entry is damaged (" + otherEntry.Reason + ")",
                      otherEntry.Status == CatalogRecordStatus.Invalid && otherEntry.Reason.IndexOf("someone-else", StringComparison.Ordinal) >= 0);

                // An unrelated duplicate of a member beside an installed entry: the update keeps it, names it, and the entry
                // reads as shadowed (design 2.3: other same-pack folders are reported, never planned).
                reset();
                place("copy-of-helper", helper);
                TickInstallPlan duplicate = plan(variant);
                TickInstallOutcome keptDuplicate = run(duplicate, bytes, null);
                check("tick variant: an update beside an unrelated duplicate of a member keeps it, names it, and reads as shadowed (" +
                      string.Join(", ", duplicate.Shadowed.ToArray()) + "; " + CatalogTickInstall.Freshness(duplicate, library) + ")",
                      duplicate.Shadowed.Count == 1 && duplicate.Shadowed[0] == HelperKey + ": copy-of-helper" && keptDuplicate.Complete &&
                      File.Exists(Path.Combine(library, "copy-of-helper", "animations.xml")) &&
                      CatalogTickInstall.Freshness(duplicate, library) == CompanionFreshness.Shadowed);

                // An unreadable file stops the plan with its reason, and the entry reads as unreadable.
                reset();
                using (new FileStream(helperFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    TickInstallPlan locked = plan(second);
                    TickInstallOutcome lockedOut = run(locked, BytesOf(release2), null);
                    check("tick variant: an unreadable file stops the plan with its reason (" + (lockedOut.Refusal ?? "no refusal") + ")",
                          locked.Blocked.Count == 1 && lockedOut.Refusal != null && lockedOut.Refusal.IndexOf("could not be read", StringComparison.Ordinal) >= 0 &&
                          CatalogTickInstall.Freshness(locked, library) == CompanionFreshness.Unreadable);
                }

                // A failure on the LAST member write (the main member): the operation stays open, the entry reads as
                // incomplete, and a retry writes the same ids and finishes.
                clear();
                TickInstallOutcome failedMain = run(plan(variant), bytes, faultAt("write:dp-tickpet"));
                CompanionFreshness afterFailure = CatalogTickInstall.Freshness(CatalogTickInstall.PlanVariant(pet, variant, library, bundled), library);
                TickInstallOutcome retried = run(plan(variant), bytes, null);
                check("tick variant: a failure on the last write leaves the install open, and a retry writes the same ids and finishes (" +
                      afterFailure + "; " + string.Join(", ", retried.Written.ToArray()) + (retried.Refusal != null ? "; " + retried.Refusal : "") + ")",
                      !failedMain.Complete && afterFailure == CompanionFreshness.Incomplete && retried.Complete &&
                      retried.Written.Count == 1 && retried.Written[0] == "dp-tickpet" &&
                      !Directory.Exists(Path.Combine(library, "dp-tickpet-helper-b-2")) && !CatalogTickInstall.HasPending("dp-tickpet", library) &&
                      CatalogTickInstall.Freshness(CatalogTickInstall.PlanVariant(pet, variant, library, bundled), library) == CompanionFreshness.UpToDate);

                // The first install interrupted, then CANCELLED locally, with no catalog: the files its rows prove it wrote
                // go, then the record and the folder.
                clear();
                run(plan(variant), bytes, faultAt("write:dp-tickpet"));
                List<CatalogUnfinished> unfinished = CatalogTickInstall.UnfinishedInstalls(library);
                TickInstallOutcome cancelled = CatalogTickInstall.Cancel("dp-tickpet", unfinished.Count > 0 ? unfinished[0].Token : null, library, null);
                check("tick variant: an interrupted first install is listed locally and cancelled without the catalog (" +
                      string.Join(", ", unfinished.ConvertAll(u => u.Id + " " + u.State).ToArray()) + "; removed " + string.Join(", ", cancelled.Removed.ToArray()) +
                      (cancelled.Error != null ? "; " + cancelled.Error : "") + ")",
                      unfinished.Count == 1 && unfinished[0].Id == "dp-tickpet" && unfinished[0].State == CatalogUnfinishedState.Pending &&
                      cancelled.Complete && cancelled.Removed.Count == 1 &&
                      !Directory.Exists(helperDir) && !Directory.Exists(mainDir) && CatalogTickInstall.UnfinishedInstalls(library).Count == 0);

                // An update interrupted after it rewrote a member (at its commit), then UNINSTALLED: the update's own bytes are
                // a written row, so the member goes.
                reset();
                TickInstallOutcome interrupted = run(plan(second), BytesOf(release2), faultAt("commit"));
                bool interruptedAfterWrite = !interrupted.Complete && Hash(library, "dp-tickpet-helper-b") == CompanionProvenance.HashBytes(helper2);
                TickInstallOutcome switchedOut = CatalogTickInstall.Uninstall("dp-tickpet", "Tick pet", library, delegate (string q) { return true; }, null);
                check("tick variant: an interrupted update then an uninstall removes the update's own member (" +
                      "removed " + string.Join(", ", switchedOut.Removed.ToArray()) + (switchedOut.Error != null ? "; " + switchedOut.Error : "") + ")",
                      interruptedAfterWrite && switchedOut.Complete && switchedOut.Removed.Contains("dp-tickpet-helper-b") && !File.Exists(helperFile) &&
                      switchedOut.Left.Count == 0 && !Directory.Exists(mainDir));

                // Two interrupted updates in a row: the second still knows the first one's writes (its rows), so the third
                // attempt asks nothing about the app's own bytes.
                reset();
                var release3 = new List<KeyValuePair<string, byte[]>>
                { new KeyValuePair<string, byte[]>(MainKey, main), new KeyValuePair<string, byte[]>(HelperKey, editedAgain) };
                CatalogTickVariant third = VariantOf("1.13.0", PackId, release3);
                TickInstallOutcome firstStop = run(plan(second), BytesOf(release2), faultAt("commit"));
                TickInstallOutcome secondStop = run(plan(third), BytesOf(release3), faultAt("write:dp-tickpet-helper-b"));
                TickInstallPlan thirdTry = plan(third);
                TickInstallOutcome thirdOut = run(thirdTry, BytesOf(release3), null);
                check("tick variant: an operation opened over an interrupted one keeps every hash the catalog wrote (" +
                      thirdTry.Questions.Count + " to agree to; " + (thirdOut.Refusal ?? thirdOut.Error ?? "finished") + ")",
                      !firstStop.Complete && !secondStop.Complete && thirdTry.Questions.Count == 0 && thirdOut.Complete &&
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
                TickInstallOutcome failedCleanup = run(plan(renamed), BytesOf(renamedMembers), faultAt("remove:dp-tickpet-helper-b"));
                CompanionFreshness openCleanup = CatalogTickInstall.Freshness(CatalogTickInstall.PlanVariant(pet, renamed, library, bundled), library);
                TickInstallOutcome finished = run(plan(renamed), BytesOf(renamedMembers), null);
                check("tick variant: a failure on cleanup keeps the old member in the open record, and the retry removes it (" +
                      openCleanup + "; removed " + string.Join(", ", finished.Removed.ToArray()) + (finished.Error != null ? "; " + finished.Error : "") + ")",
                      !failedCleanup.Complete && openCleanup == CompanionFreshness.Incomplete && finished.Complete &&
                      finished.Removed.Count == 1 && finished.Removed[0] == "dp-tickpet-helper-b" && !Directory.Exists(helperDir) &&
                      File.Exists(Path.Combine(library, "dp-tickpet-helper-c", "animations.xml")) &&
                      CatalogTickInstall.Freshness(CatalogTickInstall.PlanVariant(pet, renamed, library, bundled), library) == CompanionFreshness.UpToDate);

                // Uninstall: only what the record proves, the members first; a failure part way leaves the main member and its
                // record, and the next attempt finishes. A same-pack folder the entry did not install is never named.
                reset();
                place("aa-foreign-copy", doc("Spare", "helper", PackId));
                TickInstallOutcome halfway = CatalogTickInstall.Uninstall("dp-tickpet", "Tick pet", library, delegate (string q) { return true; },
                    faultAt("remove:dp-tickpet-helper-b"));
                bool afterHalfway = File.Exists(Path.Combine(mainDir, "animations.xml")) && File.Exists(helperFile) &&
                    CatalogTickInstall.UnfinishedInstalls(library).Exists(u => u.Id == "dp-tickpet" && u.State == CatalogUnfinishedState.Pending);
                CatalogTickInstall.ResetForSelfTest();
                TickInstallOutcome rest = CatalogTickInstall.Uninstall("dp-tickpet", "Tick pet", library, delegate (string q) { return true; }, null);
                check("tick variant: an uninstall removes only the members the record names, and one that fails part way is finished by the next (" +
                      "removed " + string.Join(", ", rest.Removed.ToArray()) + (rest.Error != null ? "; " + rest.Error : "") + ")",
                      !halfway.Complete && afterHalfway && rest.Complete && rest.Removed.Contains("dp-tickpet-helper-b") && rest.Removed.Contains("dp-tickpet") &&
                      !File.Exists(helperFile) && File.Exists(Path.Combine(library, "aa-foreign-copy", "animations.xml")) && !File.Exists(recordFile) &&
                      !Directory.Exists(mainDir));

                // Back to the classic file (a host below a raised floor, a variant withdrawn): the record's other members are
                // dropped after the write, the record stays with the classic install in it.
                reset();
                var classicBytesMap = new Dictionary<string, byte[]>(StringComparer.Ordinal) { { "", classicBytes } };
                TickInstallPlan toClassic = CatalogTickInstall.PlanInstall(pet, null, library, bundled, true);
                TickInstallOutcome back = run(toClassic, classicBytesMap, null);
                CatalogRecordRead classicRecord = CatalogTickInstall.ReadRecord("dp-tickpet", library);
                check("tick variant: going back to the classic file removes the members the record names, and keeps the record of the classic file (" +
                      string.Join(", ", back.Removed.ToArray()) + (back.Error ?? back.Refusal ?? "") + ")",
                      toClassic.Questions.Count == 0 && back.Complete && back.Removed.Count == 1 && back.Removed[0] == "dp-tickpet-helper-b" &&
                      !File.Exists(helperFile) && Hash(library, "dp-tickpet") == CompanionProvenance.HashBytes(classicBytes) &&
                      classicRecord.Status == CatalogRecordStatus.Valid && classicRecord.Record.Installed.Variant == "classic" &&
                      classicRecord.Record.Installed.Members.Count == 1 && classicRecord.Record.Installed.Members[0].Key == "");

                // Codex B's pack for round five: the main member and two helpers.
                var twoHelpers = new List<KeyValuePair<string, byte[]>>
                {
                    new KeyValuePair<string, byte[]>(MainKey, main), new KeyValuePair<string, byte[]>(HelperKey, helper),
                    new KeyValuePair<string, byte[]>("Helper_C", doc("Helper_C", "helper", PackId)),
                };

                // The rule's own legs (design 4.1, 4.2 and the amendments).
                Rule(check, new RuleFixture
                {
                    Library = library, Bundled = bundled, Pet = pet, Variant = variant, Second = second, Dropped = dropped,
                    TwoHelpers = VariantOf("1.13.0", PackId, twoHelpers), TwoHelperBytes = BytesOf(twoHelpers),
                    Bytes = bytes, Release2 = BytesOf(release2), MainOnly = BytesOf(mainOnly),
                    Main = main, Helper = helper, Helper2 = helper2, Edited = edited, EditedAgain = editedAgain,
                    ClassicBytes = classicBytes, Doc = doc,
                });
            }
            finally
            {
                CatalogTickInstall.ResetForSelfTest();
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
        internal static bool MakeJunction(string link, string target)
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

        [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileForTest(string name, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);

        /// <summary>The folder at <paramref name="path"/> opened for reading and shared with no one, as another program can
        /// hold it (.NET opens no folder): until the handle is disposed, every open that reads it is refused with a sharing
        /// violation. Throws when it cannot be opened.</summary>
        internal static Microsoft.Win32.SafeHandles.SafeFileHandle HoldFolderUnshared(string path)
        {
            const uint GenericRead = 0x80000000, OpenExisting = 3, BackupSemantics = 0x02000000;
            Microsoft.Win32.SafeHandles.SafeFileHandle handle = CreateFileForTest(path, GenericRead, 0, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException(path + " could not be held: error " + error);
            }
            return handle;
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
                    // No intent is handed over: the change is caught by the first check, before any temporary file (the check at
                    // the replace itself would also refuse, so this is what tells the two apart).
                    int staleIntents = 0;
                    CatalogAct stale = fox.WriteIfUnchanged("animations.xml", c, seenA, true,
                        new CatalogWriteHooks { BeforeReplace = delegate (CatalogReplaceIntent i) { staleIntents++; } });
                    check("catalog install: WriteIfUnchanged writes nothing over a file that changed since it was looked at (" + stale + "; " + Names(folder) + ")",
                          stale.Result == CatalogActResult.Changed && stale.Kept == null && Sha(file) == shaB && Names(folder) == "animations.xml" &&
                          staleIntents == 0);
                    clean();
                    put(a);
                    CatalogAct inCallback = fox.WriteIfUnchanged("animations.xml", c, fox.Observe("animations.xml"), true,
                        new CatalogWriteHooks { BeforeReplace = delegate (CatalogReplaceIntent i) { File.WriteAllBytes(file, b); } });
                    check("catalog install: WriteIfUnchanged writes nothing over a file changed in its intent callback (" + inCallback + "; " + Names(folder) + ")",
                          inCallback.Result == CatalogActResult.Changed && inCallback.Kept == null && Sha(file) == shaB && Names(folder) == "animations.xml");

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
                    // Reconciled at the merge (Codex F's review of the Studio head): a create whose rename answers RenamedElsewhere
                    // says only what is known, the rename as RenamedElsewhereReason says it and the removal by MarkForDeletion's
                    // answer. No seam reaches that answer on a real volume, so the reason is pinned in the outcome it is returned in.
                    string requestedLate = Path.Combine(fox.FinalPath, "late.xml"), landedLate = Path.Combine(library, "elsewhere", "late.xml");
                    const string tempForLate = "the temporary file for late.xml";
                    string unreadRemoved = CatalogFiles.Act(CatalogActResult.Unsafe, null, CatalogFiles.CreatedElsewhereReason("late.xml", null, requestedLate, 0)).ToString();
                    string elsewhereRemoved = CatalogFiles.Act(CatalogActResult.Unsafe, null, CatalogFiles.CreatedElsewhereReason("late.xml", landedLate, requestedLate, 0)).ToString();
                    string elsewhereKept = CatalogFiles.Act(CatalogActResult.Unsafe, null, CatalogFiles.CreatedElsewhereReason("late.xml", landedLate, requestedLate, 5)).ToString();
                    check("catalog install: a create whose rename landed elsewhere says what is known of the rename and of its removal (" +
                          unreadRemoved + " | " + elsewhereRemoved + " | " + elsewhereKept + ")",
                          unreadRemoved == "Unsafe: " + tempForLate + " was renamed, but its final location could not be read, and it was removed" &&
                          elsewhereRemoved == "Unsafe: " + tempForLate + " was renamed, but its final path reads " + landedLate + ", not " + requestedLate + ", and it was removed" &&
                          elsewhereKept == "Unsafe: " + tempForLate + " was renamed, but its final path reads " + landedLate + ", not " + requestedLate +
                              "; it could not be removed: " + CatalogFiles.Win32Message(5));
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
