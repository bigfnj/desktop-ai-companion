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
            }
            finally
            {
                Program.MyData = previousData;
                AppPaths.BundledOverrideForSelfTest = previousBundled;
                AppPaths.LibraryOverrideForSelfTest = previousLibrary;
                Directory.Delete(scratch, true);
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
