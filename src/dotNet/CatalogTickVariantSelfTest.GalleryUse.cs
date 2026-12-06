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

                GalleryStartup(check, store, id, libraryFile);
            }
            finally
            {
                Program.MyData = previousData;
                AppPaths.BundledOverrideForSelfTest = previousBundled;
                AppPaths.LibraryOverrideForSelfTest = previousLibrary;
                Directory.Delete(scratch, true);
            }
        }

        private static void GalleryStartup(Action<string, bool> check, AppSettingsStore store, string id, string libraryFile)
        {
            string previousOverride = Program.InitialXmlOverride;
            Xml previousActive = Animations.Xml;
            try
            {
                Program.InitialXmlOverride = "";
                Program.MyData.SetActivePetId(id);
                File.WriteAllBytes(libraryFile, new byte[] { 0xc3, 0x28 });
                string ignored, readError;
                if (CompanionCatalog.TryReadPetXml(id, out ignored, out readError) || string.IsNullOrEmpty(readError))
                    throw new InvalidOperationException("The startup fixture's malformed library file was accepted.");

                var notices = new System.Collections.Generic.List<string>();
                string RunStartup()
                {
                    notices.Clear();
                    Xml xml;
                    Animations animations;
                    bool custom;
                    StartUp.LoadActivePet(notices.Add, out xml, out animations, out custom);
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
            }
            finally
            {
                Program.InitialXmlOverride = previousOverride;
                // LoadActivePet activated the staged XML, just as normal startup does. Restore the aggregate's previous binding.
                typeof(Animations).GetProperty(nameof(Animations.Xml)).SetValue(null, previousActive);
            }
        }

        private static bool GalleryApplied(CompanionsController controller, GalleryRuntime runtime, string id, string expected)
        {
            int before = runtime.ApplyCalls;
            return controller.UsePet(id).Ok && runtime.ApplyCalls == before + 1 && runtime.AppliedId == id &&
                runtime.AppliedXml == expected && runtime.FromPack;
        }
    }
}
