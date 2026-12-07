using System;
using System.IO;
using System.Text;
using DesktopAICompanion.Options;

namespace DesktopAICompanion
{
    internal static partial class CatalogTickVariantSelfTest
    {
        private sealed class GalleryRuntime : ICompanionRuntime
        {
            public string ActivePetId { get { return Program.MyData.GetActivePetId(); } }
            internal int ApplyCalls;
            internal string AppliedId, AppliedXml;
            internal bool FromPack, Accept = true;

            public bool LoadNewXMLFromString(string xml, bool fromPack)
            {
                ApplyCalls++;
                AppliedId = ActivePetId;
                AppliedXml = xml;
                FromPack = fromPack;
                return Accept;
            }

            public bool AddPetFromTray(string id) { throw new InvalidOperationException("Unexpected gallery Add."); }
        }

        internal static void GalleryUse(Action<string, bool> check)
        {
            string previousLibrary = AppPaths.LibraryOverrideForSelfTest;
            string previousBundled = AppPaths.BundledOverrideForSelfTest;
            LocalData previousData = Program.MyData;
            string scratch = Directory.CreateTempSubdirectory("gu-").FullName;
            try
            {
                string library = Path.Combine(scratch, "library");
                string bundled = Directory.CreateDirectory(Path.Combine(scratch, "bundled")).FullName;
                AppPaths.LibraryOverrideForSelfTest = library;
                AppPaths.BundledOverrideForSelfTest = bundled;
                string settings = Path.Combine(scratch, "settings.json");
                // Seed the cadence so LocalData never consults an ambient ai-settings.json for migration.
                File.WriteAllText(settings, "{\"schemaVersion\":2,\"randomDropEnabled\":false}");
                var store = new AppSettingsStore(settings, new string[0]);
                Program.MyData = new LocalData(store);
                var runtime = new GalleryRuntime();
                var controller = new CompanionsController(runtime);

                const string id = "gallery-choice";
                const string installed = "<animations><header><title>Library \u2605</title></header></animations>";
                const string shipped = "<animations><header><title>Bundled</title></header></animations>";
                string bundledFile = Path.Combine(Directory.CreateDirectory(Path.Combine(bundled, id)).FullName, "animations.xml");
                File.WriteAllText(bundledFile, shipped, new UTF8Encoding(false));
                bool selected = GalleryApplied(controller, runtime, id, shipped); // missing library root
                Directory.CreateDirectory(library);
                selected &= GalleryApplied(controller, runtime, id, shipped); // missing pet directory
                string libraryFile = Path.Combine(Directory.CreateDirectory(Path.Combine(library, id)).FullName, "animations.xml");
                selected &= GalleryApplied(controller, runtime, id, shipped); // missing library document
                File.WriteAllText(libraryFile, installed, new UTF8Encoding(false));
                selected &= GalleryApplied(controller, runtime, id, installed);
                File.WriteAllText(libraryFile, installed, new UnicodeEncoding(true, true));
                selected &= GalleryApplied(controller, runtime, id, installed);
                selected &= GalleryApplied(controller, runtime, CompanionCatalog.BuiltInPetId, Properties.Resources.animations);
                check("GALLERY_SELECTED_SOURCE", selected);

                const string prior = "gallery-previous";
                Program.MyData.SetActivePetId(prior);
                int calls = runtime.ApplyCalls, writes = store.DurableWrites;
                File.Delete(libraryFile);
                Directory.CreateDirectory(libraryFile);
                OpResult wrongKind = controller.UsePet(id);
                bool refused = !wrongKind.Ok && !string.IsNullOrWhiteSpace(wrongKind.Message) &&
                    runtime.ApplyCalls == calls && Program.MyData.GetActivePetId() == prior;
                Directory.Delete(libraryFile);
                File.WriteAllBytes(libraryFile, new byte[] { 0xc3, 0x28 });
                OpResult malformed = controller.UsePet(id);
                refused &= !malformed.Ok && !string.IsNullOrWhiteSpace(malformed.Message) &&
                    runtime.ApplyCalls == calls && store.DurableWrites == writes && Program.MyData.GetActivePetId() == prior;

                // A readable candidate can also be declined by the runtime. Its one apply must roll the selection back.
                File.WriteAllText(libraryFile, "<incomplete", new UTF8Encoding(false));
                runtime.Accept = false;
                OpResult rejected = controller.UsePet(id);
                var reopened = new LocalData(new AppSettingsStore(settings, new string[0]));
                refused &= !rejected.Ok && runtime.ApplyCalls == calls + 1 && runtime.AppliedXml == "<incomplete" &&
                    runtime.AppliedId == id && runtime.FromPack && Program.MyData.GetActivePetId() == prior && reopened.GetActivePetId() == prior;
                check("GALLERY_REFUSAL_PRESERVES_ACTIVE", refused);

                GalleryStartup(check, store, settings, id, libraryFile, bundledFile);
                GalleryTrayNotification(check);
            }
            finally
            {
                Program.MyData = previousData;
                AppPaths.BundledOverrideForSelfTest = previousBundled;
                AppPaths.LibraryOverrideForSelfTest = previousLibrary;
                Directory.Delete(scratch, true);
            }
        }

        private static void GalleryStartup(Action<string, bool> check, AppSettingsStore store, string settings, string id, string libraryFile, string bundledFile)
        {
            string previousOverride = Program.InitialXmlOverride;
            string previousOverridePath = Program.InitialXmlOverridePath;
            Xml previousActive = Animations.Xml;
            try
            {
                Program.InitialXmlOverride = "";
                Program.InitialXmlOverridePath = "";
                Program.MyData.SetActivePetId(id);
                File.WriteAllBytes(libraryFile, new byte[] { 0xc3, 0x28 });
                string ignored, readError;
                if (CompanionCatalog.TryReadPetXml(id, out ignored, out readError) || string.IsNullOrEmpty(readError))
                    throw new InvalidOperationException("The startup fixture's malformed library file was accepted.");

                var notices = new System.Collections.Generic.List<string>();
                Action pendingSubmission = null;
                string RunStartup(bool reopen = false, bool submit = true)
                {
                    notices.Clear();
                    pendingSubmission = null;
                    if (reopen) Program.MyData = new LocalData(new AppSettingsStore(settings, new string[0]));
                    Xml xml;
                    Animations animations;
                    bool custom;
                    StartUp.LoadActivePet((message, submitted) =>
                    {
                        notices.Add(message);
                        pendingSubmission = submitted;
                        if (submit && submitted != null) submitted();
                    }, out xml, out animations, out custom);
                    using (xml)
                    using (animations) return animations.PetTypeId;
                }

                Program.MyData.SetXml("", "");
                string runtimeId = RunStartup();
                var reopened = new LocalData(store);
                bool builtIn = runtimeId == CompanionCatalog.BuiltInPetId && reopened.GetActivePetId() == id &&
                    reopened.GetXml() == "" && notices.Count == 1 &&
                    notices[0] == "Running the built-in " + CompanionCatalog.BuiltInPetId + " for '" + id +
                        "'. The companion file could not be read (" + readError + "). There is no copy in settings.";

                string snapshot = Properties.Resources.animations + "\n<!-- previously selected snapshot -->";
                string marker = ActiveCompanionSource.PackMarker(snapshot);
                Program.MyData.SetXml(snapshot, marker);
                runtimeId = RunStartup();
                reopened = new LocalData(store);
                bool saved = runtimeId == id && reopened.GetActivePetId() == id && reopened.GetXml() == snapshot &&
                    reopened.GetXmlSource() == marker && notices.Count == 1 &&
                    notices[0] == "Running the saved copy of '" + id + "'. Companion file: " + readError;

                // A present file that fails at staging also falls back to the saved copy, with the stager's reason.
                const string invalidXml = "<incomplete";
                File.WriteAllText(libraryFile, invalidXml, new UTF8Encoding(false));
                Xml rejectedXml;
                Animations rejectedAnimations;
                string stageError;
                if (StartUp.TryStageRuntime(invalidXml, 1.0, out rejectedXml, out rejectedAnimations, out stageError))
                    throw new InvalidOperationException("The startup fixture's malformed XML staged.");
                saved &= RunStartup() == id && notices.Count == 1 &&
                    notices[0] == "Running the saved copy of '" + id + "'. Companion file: " + stageError;

                // A present, empty file is readable and contains no XML. Its diagnostic must not call it missing.
                File.WriteAllText(libraryFile, " ", new UTF8Encoding(false));
                saved &= RunStartup() == id && notices.Count == 1 &&
                    notices[0] == "Running the saved copy of '" + id + "'. Companion file: The companion file contains no XML text.";

                // When both sources fail, identify each cause, and preserve the selected id and the failing copy.
                File.WriteAllBytes(libraryFile, new byte[] { 0xc3, 0x28 });
                Program.MyData.SetXml(invalidXml, ActiveCompanionSource.PackMarker(invalidXml));
                builtIn &= RunStartup() == CompanionCatalog.BuiltInPetId && notices.Count == 1 &&
                    notices[0] == "Running the built-in " + CompanionCatalog.BuiltInPetId + " for '" + id +
                        "'. Companion file: " + readError + " Saved copy: " + stageError;
                reopened = new LocalData(store);
                builtIn &= reopened.GetActivePetId() == id && reopened.GetXml() == invalidXml;

                // An intentional hand-loaded selection needs no fallback warning, even if a library file cannot be read.
                Program.MyData.SetXml(snapshot, ActiveCompanionSource.CustomMarker(snapshot));
                saved &= RunStartup() == id && notices.Count == 0;
                check("GALLERY_STARTUP_BUILTIN_NOTICE", builtIn);
                check("GALLERY_STARTUP_SNAPSHOT_NOTICE", saved);

                // Each simulated cold launch reopens settings.json. A declined or dropped tray message must be
                // offered again, while reasons already delivered remain quiet throughout this fallback episode.
                Program.MyData.SetXml(snapshot, marker);
                bool once = RunStartup(reopen: true, submit: false) == id && notices.Count == 1 && pendingSubmission != null;
                once &= RunStartup(reopen: true) == id && notices.Count == 1;
                once &= RunStartup(reopen: true) == id && notices.Count == 0;
                File.Delete(libraryFile);
                File.Delete(bundledFile);
                once &= RunStartup(reopen: true) == id && notices.Count == 1 &&
                    notices[0].Contains("Pet '" + id + "' was not found.");
                once &= RunStartup(reopen: true) == id && notices.Count == 0 &&
                    Program.MyData.GetXml() == snapshot && Program.MyData.GetActivePetId() == id;
                File.WriteAllText(libraryFile, " ", new UTF8Encoding(false));
                once &= RunStartup(reopen: true) == id && notices.Count == 1;
                File.WriteAllBytes(libraryFile, new byte[] { 0xc3, 0x28 });
                once &= RunStartup(reopen: true) == id && notices.Count == 0;
                once &= Program.MyData.GetActivePetId() == id && Program.MyData.GetXml() == snapshot &&
                    Program.MyData.GetXmlSource() == marker;

                // A healthy launch resets the episode. A queued message from the old selection cannot
                // mark a later selection as notified, even when the same id is selected again.
                File.WriteAllText(libraryFile, snapshot, new UTF8Encoding(false));
                once &= RunStartup(reopen: true) == id && notices.Count == 0;
                File.WriteAllBytes(libraryFile, new byte[] { 0xc3, 0x28 });
                once &= RunStartup(reopen: true, submit: false) == id && notices.Count == 1 && pendingSubmission != null;
                Action obsolete = pendingSubmission;
                Program.MyData.SetActivePetId("gallery-elsewhere");
                Program.MyData.SetActivePetId(id);
                if (obsolete != null) obsolete();
                once &= RunStartup(reopen: true) == id && notices.Count == 1;
                once &= RunStartup(reopen: true) == id && notices.Count == 0;

                // The same bad file now requires the built-in. That new outcome deserves one warning of
                // its own; a different failure while running the built-in also deserves one.
                Program.MyData.SetXml("", "");
                once &= RunStartup(reopen: true) == CompanionCatalog.BuiltInPetId && notices.Count == 1;
                once &= RunStartup(reopen: true) == CompanionCatalog.BuiltInPetId && notices.Count == 0;
                File.Delete(libraryFile);
                once &= RunStartup(reopen: true) == CompanionCatalog.BuiltInPetId && notices.Count == 1;
                once &= RunStartup(reopen: true) == CompanionCatalog.BuiltInPetId && notices.Count == 0 &&
                    Program.MyData.GetActivePetId() == id && Program.MyData.GetXml() == "";
                check("GALLERY_STARTUP_SAVED_NOTICE_ONCE", once);

                // N-petload-localxml-notice-01: a localxml= file that cannot run is what the notice names, not the
                // selected pet, which this launch never tried. The selected pet keeps its own delivered record: the
                // launch adds no cause and clears none, and the file's failure is said again on the next launch that
                // passes it.
                string causesBefore = SavedNoticeCauses(settings);
                Program.InitialXmlOverride = invalidXml;
                Program.InitialXmlOverridePath = Path.Combine("hand-made", "hand-made.xml");
                string expectedLocal = "Running the built-in " + CompanionCatalog.BuiltInPetId +
                    ": the localxml= file 'hand-made.xml' could not run. " + stageError;
                bool localText = RunStartup(reopen: true) == CompanionCatalog.BuiltInPetId && notices.Count == 1 &&
                    notices[0] == expectedLocal;
                string causesAfter = SavedNoticeCauses(settings);
                reopened = new LocalData(store);
                bool localRecord = causesBefore.Length > 0 && causesAfter == causesBefore &&
                    reopened.GetActivePetId() == id && reopened.GetXml() == "";
                localRecord &= RunStartup(reopen: true) == CompanionCatalog.BuiltInPetId && notices.Count == 1 &&
                    SavedNoticeCauses(settings) == causesBefore;
                check("GALLERY_STARTUP_LOCALXML_TEXT", localText);
                check("GALLERY_STARTUP_LOCALXML_RECORD", localRecord);
            }
            finally
            {
                Program.InitialXmlOverride = previousOverride;
                Program.InitialXmlOverridePath = previousOverridePath;
                // LoadActivePet activated the staged XML, just as normal startup does. Restore the aggregate's previous binding.
                typeof(Animations).GetProperty(nameof(Animations.Xml)).SetValue(null, previousActive);
            }
        }

        /// <summary>The delivered start-up notice causes settings.json holds, in order, or "" when it holds none.</summary>
        private static string SavedNoticeCauses(string settings)
        {
            var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(settings)) as System.Text.Json.Nodes.JsonObject;
            var causes = document == null ? null : document["startupNoticeCauses"] as System.Text.Json.Nodes.JsonArray;
            if (causes == null) return "";
            var joined = new StringBuilder();
            foreach (System.Text.Json.Nodes.JsonNode cause in causes)
                joined.Append(cause == null ? "(null)" : cause.GetValue<string>()).Append(';');
            return joined.ToString();
        }

        private static bool GalleryApplied(CompanionsController controller, GalleryRuntime runtime, string id, string expected)
        {
            int before = runtime.ApplyCalls;
            return controller.UsePet(id).Ok && runtime.ApplyCalls == before + 1 && runtime.AppliedId == id &&
                runtime.AppliedXml == expected && runtime.FromPack;
        }
    }
}
