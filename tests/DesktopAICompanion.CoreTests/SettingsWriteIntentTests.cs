using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace DesktopAICompanion
{
    internal static partial class Program
    {
        private static void TestSettingsExplicitWrites()
        {
            string path = Path.Combine(_testRoot, "settings-write-intent.json");
            LocalData Open() { return new LocalData(new AppSettingsStore(path, new string[0])); }
            var firstStore = new AppSettingsStore(path, new string[0]);
            var first = new LocalData(firstStore);
            var second = Open();
            double defaultVolume = AppSettingsDocument.CreateDefault().Volume;

            AssertTrue(second.SetVolume(0.8) && second.SetThemeMode("dark"), "Could not set up the sibling writer.");
            bool direct = first.SetVolume(defaultVolume);
            var afterDirect = Open();
            direct &= Math.Abs(afterDirect.GetVolume() - defaultVolume) < 0.000001 && afterDirect.GetThemeMode() == "dark";
            string backupPath = path + ".bak";
            File.WriteAllText(path, "\n" + File.ReadAllText(path) + "\n");
            byte[] formattedPrimary = File.ReadAllBytes(path);
            byte[] priorBackup = File.ReadAllBytes(backupPath);
            int writesBefore = firstStore.DurableWrites;
            bool alreadyDurable = first.SetVolume(defaultVolume) && firstStore.DurableWrites == writesBefore &&
                formattedPrimary.SequenceEqual(File.ReadAllBytes(path)) && priorBackup.SequenceEqual(File.ReadAllBytes(backupPath));
            AssertTrue(alreadyDurable, "An already durable reapply must preserve the primary and backup bytes without another write.");

            JsonObject edited = JsonNode.Parse(File.ReadAllText(path)).AsObject();
            edited["volume"] = 2;
            File.WriteAllText(path, edited.ToJsonString());
            byte[] beforeRepair = File.ReadAllBytes(path);
            writesBefore = firstStore.DurableWrites;
            bool repaired = first.SetSpeechEnabled(first.GetSpeechEnabled()) && firstStore.DurableWrites == writesBefore + 1 &&
                JsonNode.Parse(File.ReadAllText(path))["volume"].GetValue<double>() == 1.0 &&
                beforeRepair.SequenceEqual(File.ReadAllBytes(backupPath));

            AssertTrue(second.SetVolume(0.7), "Could not change the volume before Reset.");
            bool reset;
            using (LocalData.Batch batch = first.BeginBatch(reapplyUnchanged: true))
            {
                first.SetVolume(defaultVolume);
                reset = batch.Commit();
            }
            var afterReset = Open();
            reset &= Math.Abs(afterReset.GetVolume() - defaultVolume) < 0.000001 && afterReset.GetThemeMode() == "dark";

            AssertTrue(second.SetVolume(0.9), "Could not change the volume before Apply.");
            using (LocalData.Batch batch = first.BeginBatch(reapplyUnchanged: false))
            {
                first.SetVolume(defaultVolume);
                first.SetSpeechDuration(19);
                AssertTrue(batch.Commit(), "The form-wide Apply did not commit.");
            }
            using (first.BeginBatch(reapplyUnchanged: true)) { first.SetVolume(defaultVolume); }
            bool failedCommit;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (LocalData.Batch held = first.BeginBatch(reapplyUnchanged: true))
            {
                first.SetVolume(defaultVolume);
                failedCommit = !held.Commit();
            }
            AssertTrue(first.SetSpeechDuration(20), "Could not save after abandoning the reset.");
            var afterApply = Open();
            bool untouched = Math.Abs(afterApply.GetVolume() - 0.9) < 0.000001 && afterApply.GetSpeechDuration() == 20;

            AssertTrue(second.SetPetMonitor("alpha", 1) && second.SetPetMonitor("bravo", 2), "Could not set up the monitor pins.");
            bool unpinned = first.SetPetMonitor("ALPHA", -1);
            var afterPin = Open();
            unpinned &= afterPin.GetPetMonitor("alpha", 3) == -1 && afterPin.GetPetMonitor("bravo", 3) == 2;

            var legacyStore = new AppSettingsStore(path, new string[0]);
            var legacy = legacyStore.Load();
            legacy.PetSizes.Add(new CompanionSizeEntry { Id = "alpha", Level = 2 });
            AssertTrue(legacyStore.Save(legacy), "Could not seed a legacy level-only size override.");
            var clearing = Open();
            AssertTrue(clearing.GetEffectivePetScalePercent("alpha") == 200 && Open().SetPetScalePercent("alpha", 175),
                "Could not obtain a stale view of a level-only override.");
            bool cleared = clearing.SetPetScalePercent("alpha", 0);
            var afterSize = Open();
            cleared &= afterSize.GetEffectivePetScalePercent("alpha") == 100 &&
                !legacyStore.Load().PetSizes.Exists(entry => entry.Id == "alpha");

            AssertTrue(direct && repaired && reset && failedCommit && untouched && unpinned && cleared,
                "Expected explicit volume reapply and reset to win, form Apply and rollback to keep the sibling volume, " +
                "and a named unpin to preserve the sibling pin (direct " + direct + ", reset " + reset +
                ", normalization persisted " + repaired + ", failed commit " + failedCommit +
                ", unrelated " + untouched + ", keyed " + unpinned + ", legacy size clear " + cleared + ").");
            bool speech = first.GetSpeechEnabled();
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                AssertFalse(first.SetSpeechEnabled(speech), "A same-value setter must report an unreadable store.");
                using (LocalData.Batch noChange = first.BeginBatch(reapplyUnchanged: true))
                {
                    AssertTrue(first.SetSpeechEnabled(speech), "Could not stage a same-value Reset.");
                    AssertFalse(noChange.Commit(), "A same-value Reset must report an unreadable store.");
                }
            }
            AssertTrue(first.SetSpeechEnabled(speech), "Reapplying the setting after release should succeed.");
            CheckObservedPetMix();
            CheckSettingsWriteThroughIntent();
        }

        private static void DeliverStartupNotice(LocalData settings, string pet, string cause)
        {
            Action deliver = settings.PrepareStartupNotice(pet, cause);
            AssertTrue(deliver != null, "The fresh startup notice could not be prepared.");
            deliver();
        }

        private static void CheckCaseOnlyPetStartupNotices()
        {
            string path = Path.Combine(_testRoot, "settings-case-only-pet-notices.json");
            AppSettingsStore OpenStore() => new AppSettingsStore(path, Array.Empty<string>());
            var settings = new LocalData(OpenStore());
            AssertTrue(settings.SetActivePetId("alpha"), "Could not select the initial pet.");
            string cause = new string('a', 64);
            DeliverStartupNotice(settings, "alpha", cause);
            AssertTrue(settings.SetActivePetId("ALPHA"), "Could not reselect the same pet with different casing.");
            AssertTrue(new LocalData(OpenStore()).PrepareStartupNotice("alpha", cause) == null,
                "Reselecting the same pet with different casing repeated its delivered notice.");

            var store = OpenStore();
            var document = store.Load();
            document.ActivePetId = string.Equals(document.ActivePetId, "alpha", StringComparison.Ordinal) ? "ALPHA" : "alpha";
            AssertTrue(store.Save(document), "Could not save the case-only settings edit.");
            AssertTrue(new LocalData(OpenStore()).PrepareStartupNotice("alpha", cause) == null,
                "Saving a case-only ID edit repeated the same pet's delivered notice.");
        }

        private static void TestSamePetStartupNotices()
        {
            string path = Path.Combine(_testRoot, "settings-same-pet-notices.json");
            AppSettingsStore OpenStore() => new AppSettingsStore(path, Array.Empty<string>());
            var selector = new LocalData(OpenStore());
            AssertTrue(selector.SetActivePetId("alpha"), "Could not seed the active pet.");
            var sibling = new LocalData(OpenStore());
            string cause = new string('a', 64);
            DeliverStartupNotice(sibling, "alpha", cause);
            AssertTrue(OpenStore().Load().StartupNoticeCauses?.SequenceEqual(new[] { cause }) == true,
                "The sibling's delivery was not durable before reselection.");

            bool saved = selector.SetActivePetId("alpha");
            var durable = OpenStore().Load();
            var reopened = new LocalData(OpenStore());
            AssertTrue(saved && durable.ActivePetId == "alpha" &&
                durable.StartupNoticeCauses?.SequenceEqual(new[] { cause }) == true &&
                reopened.PrepareStartupNotice("alpha", cause) == null,
                "Explicitly reselecting the persisted pet must preserve its delivered cause.");
            CheckCaseOnlyPetStartupNotices();
        }

        private static void TestStalePetStartupNotices()
        {
            string path = Path.Combine(_testRoot, "settings-stale-pet-notices.json");
            AppSettingsStore OpenStore() => new AppSettingsStore(path, Array.Empty<string>());
            var selector = new LocalData(OpenStore());
            AssertTrue(selector.SetActivePetId("alpha"), "Could not seed the stale selection.");
            var sibling = new LocalData(OpenStore());
            AssertTrue(sibling.SetActivePetId("bravo"), "Could not persist the sibling's different pet.");
            string cause = new string('b', 64);
            DeliverStartupNotice(sibling, "bravo", cause);
            var previous = OpenStore().Load();
            AssertTrue(previous.ActivePetId == "bravo" && previous.StartupNoticeCauses?.SequenceEqual(new[] { cause }) == true,
                "The different pet and its delivered cause were not durable before the stale choice.");

            // The selection is unchanged in this instance, while the sibling has persisted bravo.
            AssertTrue(selector.GetActivePetId() == "alpha", "The selecting instance must still have alpha.");
            bool saved = selector.SetActivePetId("alpha");
            var durable = OpenStore().Load();
            var reopened = new LocalData(OpenStore());
            AssertTrue(saved && durable.ActivePetId == "alpha" &&
                (durable.StartupNoticeCauses == null || durable.StartupNoticeCauses.Count == 0) &&
                reopened.PrepareStartupNotice("alpha", cause) != null,
                "An explicit stale choice must replace the other persisted pet and reset its delivered causes.");
        }

        private static void TestSupersededStartupNotice()
        {
            string path = Path.Combine(_testRoot, "settings-superseded-notice.json");
            var store = new AppSettingsStore(path, Array.Empty<string>());
            var settings = new LocalData(store);
            AssertTrue(settings.SetActivePetId("alpha") && settings.SetVolume(0.4), "Could not seed the primary and backup.");
            string oldCause = new string('c', 64);
            string newCause = new string('d', 64);
            Action stale = settings.PrepareStartupNotice("alpha", oldCause);
            Action current = settings.PrepareStartupNotice("alpha", newCause);
            AssertTrue(stale != null && current != null, "Could not prepare both callbacks for the same pet.");

            // A real Save repairs this out-of-range value. It exposes an unintended save even if
            // the invalidated callback adds no cause and the rest of the document is unchanged.
            JsonObject edited = JsonNode.Parse(File.ReadAllText(path)).AsObject();
            edited["volume"] = 2;
            File.WriteAllText(path, edited.ToJsonString());
            byte[] primary = File.ReadAllBytes(path);
            byte[] backup = File.ReadAllBytes(path + ".bak");
            int writes = store.DurableWrites;
            stale();
            bool untouched = store.DurableWrites == writes && primary.SequenceEqual(File.ReadAllBytes(path)) &&
                backup.SequenceEqual(File.ReadAllBytes(path + ".bak"));

            current();
            var durable = new AppSettingsStore(path, Array.Empty<string>()).Load();
            AssertTrue(untouched && store.DurableWrites == writes + 1 && durable.ActivePetId == "alpha" &&
                durable.Volume == 1 && durable.StartupNoticeCauses?.SequenceEqual(new[] { newCause }) == true &&
                primary.SequenceEqual(File.ReadAllBytes(path + ".bak")),
                "A superseded callback must leave both files untouched until the current generation delivers.");
        }

        private static void TestCrossPetStartupNotice()
        {
            string path = Path.Combine(_testRoot, "settings-cross-pet-delivery.json");
            AppSettingsStore OpenStore() => new AppSettingsStore(path, Array.Empty<string>());
            var alpha = new LocalData(OpenStore());
            AssertTrue(alpha.SetActivePetId("alpha"), "Could not seed alpha for the delayed delivery.");
            string alphaCause = new string('a', 64);
            string bravoCause = new string('b', 64);
            Action delayed = alpha.PrepareStartupNotice("alpha", alphaCause);
            AssertTrue(delayed != null, "Alpha's notice must be pending before the sibling changes pet.");

            var sibling = new LocalData(OpenStore());
            AssertTrue(sibling.SetActivePetId("bravo"), "Could not persist bravo before the delayed delivery.");
            DeliverStartupNotice(sibling, "bravo", bravoCause);
            var before = OpenStore().Load();
            AssertTrue(before.ActivePetId == "bravo" && before.StartupNoticeCauses?.SequenceEqual(new[] { bravoCause }) == true,
                "Bravo's own cause must be durable before alpha's callback runs.");

            delayed();
            AssertTrue(alpha.PrepareStartupNotice("alpha", alphaCause) == null,
                "The delayed callback must have recorded its cause in the originating alpha instance.");
            var after = OpenStore().Load();
            var reopened = new LocalData(OpenStore());
            AssertTrue(after.ActivePetId == "bravo" && after.StartupNoticeCauses?.SequenceEqual(before.StartupNoticeCauses) == true &&
                reopened.PrepareStartupNotice("bravo", alphaCause) != null,
                "Delivering a stale alpha notice must preserve bravo's causes and leave that notice available to bravo.");
        }

        private static void TestSiblingStartupNotices()
        {
            string path = Path.Combine(_testRoot, "settings-sibling-deliveries.json");
            AppSettingsStore OpenStore() => new AppSettingsStore(path, Array.Empty<string>());
            var first = new LocalData(OpenStore());
            AssertTrue(first.SetActivePetId("alpha"), "Could not seed the pet for both deliveries.");
            var second = new LocalData(OpenStore());
            string firstCause = new string('c', 64);
            string secondCause = new string('d', 64);
            Action firstDelivery = first.PrepareStartupNotice("alpha", firstCause);
            Action secondDelivery = second.PrepareStartupNotice("alpha", secondCause);
            AssertTrue(firstDelivery != null && secondDelivery != null, "Both siblings must start with an undelivered cause.");

            firstDelivery();
            AssertTrue(OpenStore().Load().StartupNoticeCauses?.SequenceEqual(new[] { firstCause }) == true,
                "The first cause must be durable before the second sibling delivers.");
            secondDelivery();
            var durable = OpenStore().Load();
            var causes = durable.StartupNoticeCauses;
            AssertTrue(durable.ActivePetId == "alpha" && causes?.Count == 2 && causes.Contains(firstCause) && causes.Contains(secondCause),
                "Both startup notice causes delivered by siblings on the same pet must survive.");
        }

        private static void CheckObservedPetMix()
        {
            string path = Path.Combine(_testRoot, "settings-observed-mix.json");
            List<CompanionCountEntry> Mix(params (string Id, int Count)[] entries)
            {
                return entries.Select(e => new CompanionCountEntry { Id = e.Id, Count = e.Count }).ToList();
            }
            var store = new AppSettingsStore(path, new string[0]);
            var screen = new LocalData(store);
            var previousScreen = Mix(("alpha", 1), ("bravo", 2));
            AssertTrue(screen.PersistObservedPetMix(previousScreen), "Could not seed the observed mix.");
            var sibling = new LocalData(new AppSettingsStore(path, new string[0]));
            AssertTrue(sibling.PersistObservedPetMix(Mix(("alpha", 1), ("charlie", 1))), "Could not save the sibling's observed mix.");
            bool OnDisk(params (string Id, int Count)[] expected)
            {
                var pets = new AppSettingsStore(path, new string[0]).Load().Pets;
                return pets.Count == expected.Length && expected.All(e => pets.Any(p => p.Id == e.Id && p.Count == e.Count));
            }

            // Born companions are absent from OnScreenMix. Their removal gives PersistMix the same
            // observed counts even though another instance has removed bravo and added charlie.
            byte[] primary = File.ReadAllBytes(path);
            byte[] backup = File.ReadAllBytes(path + ".bak");
            int writes = store.DurableWrites;
            AssertTrue(screen.PersistObservedPetMix(previousScreen) && OnDisk(("alpha", 1), ("charlie", 1)) &&
                writes == store.DurableWrites && primary.SequenceEqual(File.ReadAllBytes(path)) &&
                backup.SequenceEqual(File.ReadAllBytes(path + ".bak")),
                "An unchanged observed pet mix must preserve the sibling's removal and both files.");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                AssertTrue(screen.PersistObservedPetMix(previousScreen),
                    "An unchanged observed pet mix must succeed while the settings file is locked.");
            }
            var changedScreen = Mix(("alpha", 2), ("bravo", 2));
            AssertTrue(screen.PersistObservedPetMix(changedScreen) && store.DurableWrites == writes + 1 &&
                OnDisk(("alpha", 2), ("charlie", 1)), "A changed observed mix must save only its per-id delta.");
            var changedSibling = Mix(("alpha", 1), ("charlie", 2), ("delta", 1));
            AssertTrue(sibling.PersistObservedPetMix(changedSibling) && OnDisk(("alpha", 2), ("charlie", 2), ("delta", 1)),
                "A later sibling observation must preserve the other screen's changed count when saving its own changes.");
        }

        private static void CheckSettingsWriteThroughIntent()
        {
            string path = Path.Combine(_testRoot, "settings-overlapping-intent.json");
            var first = new LocalData(new AppSettingsStore(path, new string[0]));
            AssertTrue(first.SetVolume(0.4), "Could not seed the overlapping writers.");
            var sibling = new LocalData(new AppSettingsStore(path, new string[0]));
            bool BackgroundVolume(double volume) =>
                System.Threading.Tasks.Task.Run(() => first.SetVolume(volume)).GetAwaiter().GetResult();
            using (LocalData.Batch reset = first.BeginBatch(reapplyUnchanged: true))
            {
                AssertTrue(first.SetVolume(0.6) && first.SetSpeechDuration(22) && BackgroundVolume(0.7) &&
                    sibling.SetVolume(0.8) && reset.Commit(), "Could not commit the overlapping writers.");
            }
            var durable = new AppSettingsStore(path, new string[0]).Load();
            AssertTrue(durable.Volume == 0.8 && durable.SpeechDurationSeconds == 22,
                "A successful write-through must retire just its pending field before a later sibling write.");

            using (LocalData.Batch reset = first.BeginBatch(reapplyUnchanged: true))
            {
                AssertTrue(first.SetVolume(0.7), "Could not stage the explicit same-volume choice.");
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    AssertFalse(BackgroundVolume(0.5), "The held primary admitted the background write.");
                AssertTrue(reset.Commit(), "Could not commit after the held primary was released.");
            }
            AssertTrue(new AppSettingsStore(path, new string[0]).Load().Volume == 0.7,
                "A failed write-through must leave the original pending field available to commit.");
        }
    }
}
